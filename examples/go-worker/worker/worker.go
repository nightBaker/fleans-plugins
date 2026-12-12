// Package worker is a minimal Fleans external-task worker loop over the gRPC protocol in
// proto/external_task_worker.proto. It keeps one Subscribe stream open for every registered task
// type, runs each assignment on its own goroutine and reports exactly one outcome per task.
//
// Delivery is at-least-once: a task whose worker disconnects, crashes or runs past the engine's
// execution timeout is delivered again, possibly to another worker. Handlers key their side
// effects on Task.ActivityInstanceID, which stays the same across deliveries.
package worker

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"log/slog"
	"sync"
	"time"

	pb "github.com/nightBaker/fleans-plugins/examples/go-worker/internal/externaltasksv1"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
)

// Task is one delivery of a service task to this worker.
type Task struct {
	Type                string
	ActivityInstanceID  string // stable across redeliveries: the idempotency key for side effects
	ActivityID          string
	WorkflowInstanceID  string
	WorkflowID          string
	ProcessDefinitionID string
	BusinessID          string
	Inputs              map[string]any // the task's input mappings, already evaluated by the engine
	Variables           map[string]any // only the variables the registration asked for
}

// Handler runs one task. Return the result (merged into the workflow, or read by the task's output
// mappings), a *BPMNError to fail it with a BPMN error code, ErrDeferred when the outcome is
// reported later over REST, or any other error to fail it with code "500".
//
// ctx is cancelled when the engine stops waiting for the task or the connection drops; the task is
// then not reported and the engine delivers it again.
type Handler func(ctx context.Context, task Task) (map[string]any, error)

// BPMNError fails the task with Code, which an error boundary event with that errorCode catches.
type BPMNError struct {
	Code    string
	Message string
}

func (e *BPMNError) Error() string { return e.Code + ": " + e.Message }

// ErrDeferred tells the engine the worker took the task but its outcome comes later, through
// POST /Execution/complete-activity or fail-activity with the activity instance id.
var ErrDeferred = errors.New("task deferred")

// Registration announces one task type and the handler that runs it.
type Registration struct {
	TaskType      string
	DisplayName   string
	Category      string
	Version       string              // SemVer; empty registers a versionless worker
	Parameters    []*pb.ParameterSpec // the editor's typed inputs and the input contract; nil for free-form
	AllVariables  bool                // receive every visible variable in Task.Variables
	VariableNames []string            // or only these top-level variables
	Handler       Handler
}

// Worker is one worker process. Name must be unique per process (e.g. "<host>-<pid>").
type Worker struct {
	Client             pb.ExternalTaskWorkerClient
	Name               string
	Registrations      []Registration
	MaxConcurrentTasks int           // default 32
	ReconnectDelay     time.Duration // default 5s
	// A stream silent for this long is treated as dead (a half-open connection) and re-opened.
	// Keep it well above the engine's Fleans:ExternalTasks:HeartbeatInterval (15s by default), or
	// the worker drops the stream, and with it every running task, between heartbeats. Default 60s.
	IdleTimeout time.Duration
	Logger      *slog.Logger

	handlers map[string]Handler
	running  sync.Map // task token -> context.CancelFunc
}

// reportRetryDelays are the pauses between attempts to report an outcome on a transient error.
var reportRetryDelays = []time.Duration{200 * time.Millisecond, time.Second, 5 * time.Second}

// Run subscribes and processes tasks until ctx is cancelled, re-subscribing after ReconnectDelay
// whenever the stream ends.
func (w *Worker) Run(ctx context.Context) error {
	if w.Client == nil || w.Name == "" || len(w.Registrations) == 0 {
		return errors.New("worker: Client, Name and at least one Registration are required")
	}
	if w.MaxConcurrentTasks <= 0 {
		w.MaxConcurrentTasks = 32
	}
	if w.ReconnectDelay <= 0 {
		w.ReconnectDelay = 5 * time.Second
	}
	if w.IdleTimeout <= 0 {
		w.IdleTimeout = 60 * time.Second
	}
	if w.Logger == nil {
		w.Logger = slog.Default()
	}
	w.handlers = make(map[string]Handler, len(w.Registrations))
	for _, r := range w.Registrations {
		if r.TaskType == "" || r.Handler == nil {
			return errors.New("worker: every Registration needs a TaskType and a Handler")
		}
		if _, dup := w.handlers[r.TaskType]; dup {
			return fmt.Errorf("worker: task type %q is registered twice", r.TaskType)
		}
		w.handlers[r.TaskType] = r.Handler
	}

	slots := make(chan struct{}, w.MaxConcurrentTasks)
	request := w.subscribeRequest()
	for {
		err := w.subscribeOnce(ctx, request, slots)
		if ctx.Err() != nil {
			return nil
		}
		w.Logger.Warn("lost the connection to the Fleans engine; re-subscribing",
			"error", err, "delay", w.ReconnectDelay)
		select {
		case <-ctx.Done():
			return nil
		case <-time.After(w.ReconnectDelay):
		}
	}
}

// subscribeOnce holds one Subscribe stream until it ends. Tasks still running when it ends are
// cancelled and not reported: the engine delivers them again.
func (w *Worker) subscribeOnce(ctx context.Context, request *pb.SubscribeRequest, slots chan struct{}) error {
	connCtx, cancel := context.WithCancel(ctx)
	var tasks sync.WaitGroup
	defer func() {
		cancel()
		tasks.Wait()
	}()

	stream, err := w.Client.Subscribe(connCtx, request)
	if err != nil {
		return err
	}

	// Watchdog: the engine heartbeats every few seconds, so silence means a half-open connection.
	idle := time.AfterFunc(w.IdleTimeout, cancel)
	defer idle.Stop()

	connected := false
	for {
		command, err := stream.Recv()
		if err != nil {
			if connCtx.Err() != nil && ctx.Err() == nil {
				return fmt.Errorf("no message from the engine for %s", w.IdleTimeout)
			}
			return err
		}
		idle.Reset(w.IdleTimeout)
		if !connected {
			connected = true
			w.Logger.Info("subscribed to the Fleans engine", "worker", w.Name, "taskTypes", len(request.TaskTypes))
		}

		switch c := command.Command.(type) {
		case *pb.WorkerCommand_Task:
			// Register the task's cancel func before reading the next command, so a cancellation
			// sent right after the assignment always finds it.
			taskCtx, cancelTask := context.WithCancel(connCtx)
			w.running.Store(c.Task.TaskToken, cancelTask)
			tasks.Add(1)
			go func() {
				defer tasks.Done()
				defer w.running.Delete(c.Task.TaskToken)
				defer cancelTask()
				w.runTask(connCtx, taskCtx, c.Task, slots)
			}()
		case *pb.WorkerCommand_Cancel:
			if stop, ok := w.running.Load(c.Cancel.TaskToken); ok {
				w.Logger.Info("the engine cancelled a task", "taskToken", c.Cancel.TaskToken)
				stop.(context.CancelFunc)()
			}
		case *pb.WorkerCommand_Heartbeat:
			// Nothing to do: receiving it already reset the watchdog.
		}
	}
}

// runTask runs one assignment under taskCtx (cancelled by a TaskCancellation) and reports its
// outcome under connCtx.
func (w *Worker) runTask(connCtx, taskCtx context.Context, assignment *pb.TaskAssignment, slots chan struct{}) {
	// Wait for a free slot without blocking the stream, so cancellations still get through.
	select {
	case slots <- struct{}{}:
		defer func() { <-slots }()
	case <-taskCtx.Done():
		return
	}

	log := w.Logger.With("taskType", assignment.TaskType, "activityId", assignment.ActivityId,
		"activityInstanceId", assignment.ActivityInstanceId)
	result, err := w.execute(taskCtx, assignment)
	if taskCtx.Err() != nil {
		log.Info("task cancelled; not reported, the engine delivers it again")
		return
	}

	report := func(ctx context.Context) error {
		var bpmnErr *BPMNError
		switch {
		case err == nil:
			_, e := w.Client.CompleteTask(ctx, &pb.CompleteTaskRequest{TaskToken: assignment.TaskToken, ResultJson: result})
			return e
		case errors.Is(err, ErrDeferred):
			_, e := w.Client.DeferTask(ctx, &pb.DeferTaskRequest{TaskToken: assignment.TaskToken})
			return e
		case errors.As(err, &bpmnErr):
			_, e := w.Client.FailTask(ctx, &pb.FailTaskRequest{TaskToken: assignment.TaskToken, Code: bpmnErr.Code, Message: bpmnErr.Message})
			return e
		default:
			_, e := w.Client.FailTask(ctx, &pb.FailTaskRequest{TaskToken: assignment.TaskToken, Code: "500", Message: err.Error()})
			return e
		}
	}

	for attempt := 0; ; attempt++ {
		reportErr := report(connCtx)
		if reportErr == nil {
			log.Info("task reported", "outcome", outcome(err))
			return
		}
		code := status.Code(reportErr)
		if code == codes.FailedPrecondition {
			// The task is no longer held by this delivery (finished, cancelled or redelivered).
			log.Info("the engine no longer waits for this task; report ignored", "error", reportErr)
			return
		}
		if attempt >= len(reportRetryDelays) || !transient(code) {
			log.Error("could not report the task; the engine delivers it again", "error", reportErr)
			return
		}
		select {
		case <-connCtx.Done():
			return
		case <-time.After(reportRetryDelays[attempt]):
		}
	}
}

// execute decodes the assignment, runs its handler and encodes the result as a JSON object.
func (w *Worker) execute(ctx context.Context, a *pb.TaskAssignment) (string, error) {
	handler, ok := w.handlers[a.TaskType]
	if !ok {
		return "", fmt.Errorf("no handler for task type %q", a.TaskType)
	}
	task := Task{
		Type:                a.TaskType,
		ActivityInstanceID:  a.ActivityInstanceId,
		ActivityID:          a.ActivityId,
		WorkflowInstanceID:  a.WorkflowInstanceId,
		WorkflowID:          a.WorkflowId,
		ProcessDefinitionID: a.GetProcessDefinitionId(),
		BusinessID:          a.GetBusinessId(),
	}
	var err error
	if task.Inputs, err = decodeObject(a.InputsJson); err != nil {
		return "", fmt.Errorf("inputs_json: %w", err)
	}
	if task.Variables, err = decodeObject(a.VariablesJson); err != nil {
		return "", fmt.Errorf("variables_json: %w", err)
	}

	result, err := callHandler(ctx, handler, task)
	if err != nil {
		return "", err
	}
	if result == nil {
		result = map[string]any{}
	}
	encoded, err := json.Marshal(result)
	if err != nil {
		return "", fmt.Errorf("encode result: %w", err)
	}
	return string(encoded), nil
}

// callHandler turns a handler panic into a "500" failure instead of crashing the process.
func callHandler(ctx context.Context, h Handler, task Task) (result map[string]any, err error) {
	defer func() {
		if r := recover(); r != nil {
			err = fmt.Errorf("handler panicked: %v", r)
		}
	}()
	return h(ctx, task)
}

func decodeObject(s string) (map[string]any, error) {
	m := map[string]any{}
	if s == "" {
		return m, nil
	}
	if err := json.Unmarshal([]byte(s), &m); err != nil {
		return nil, err
	}
	return m, nil
}

func (w *Worker) subscribeRequest() *pb.SubscribeRequest {
	request := &pb.SubscribeRequest{WorkerName: w.Name}
	for _, r := range w.Registrations {
		t := &pb.TaskTypeRegistration{
			TaskType:      r.TaskType,
			AllVariables:  r.AllVariables,
			VariableNames: r.VariableNames,
		}
		if r.DisplayName != "" {
			t.DisplayName = &r.DisplayName
		}
		if r.Category != "" {
			t.Category = &r.Category
		}
		if r.Version != "" {
			t.Version = &r.Version
		}
		if r.Parameters != nil {
			t.ParameterSchema = &pb.ParameterSchema{Parameters: r.Parameters}
		}
		request.TaskTypes = append(request.TaskTypes, t)
	}
	return request
}

func transient(code codes.Code) bool {
	switch code {
	case codes.Unavailable, codes.DeadlineExceeded, codes.Internal, codes.ResourceExhausted:
		return true
	}
	return false
}

func outcome(err error) string {
	var bpmnErr *BPMNError
	switch {
	case err == nil:
		return "completed"
	case errors.Is(err, ErrDeferred):
		return "deferred"
	case errors.As(err, &bpmnErr):
		return "failed:" + bpmnErr.Code
	default:
		return "failed:500"
	}
}
