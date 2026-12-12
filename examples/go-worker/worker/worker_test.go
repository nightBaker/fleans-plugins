package worker

import (
	"context"
	"encoding/json"
	"errors"
	"net"
	"sync"
	"testing"
	"time"

	pb "github.com/nightBaker/fleans-plugins/examples/go-worker/internal/externaltasksv1"
	"google.golang.org/grpc"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/test/bufconn"
)

// fakeEngine is an in-memory ExternalTaskWorker server: each Subscribe stream sends the commands
// pushed to it, and every report lands in reports.
type fakeEngine struct {
	pb.UnimplementedExternalTaskWorkerServer

	subscribed chan *pb.SubscribeRequest
	commands   chan *pb.WorkerCommand
	reports    chan any
	dropStream chan struct{}
}

func (f *fakeEngine) Subscribe(req *pb.SubscribeRequest, stream grpc.ServerStreamingServer[pb.WorkerCommand]) error {
	f.subscribed <- req
	for {
		select {
		case <-stream.Context().Done():
			return nil
		case <-f.dropStream:
			return errors.New("stream dropped")
		case c := <-f.commands:
			if err := stream.Send(c); err != nil {
				return err
			}
		}
	}
}

func (f *fakeEngine) CompleteTask(_ context.Context, r *pb.CompleteTaskRequest) (*pb.CompleteTaskResponse, error) {
	f.reports <- r
	return &pb.CompleteTaskResponse{}, nil
}

func (f *fakeEngine) FailTask(_ context.Context, r *pb.FailTaskRequest) (*pb.FailTaskResponse, error) {
	f.reports <- r
	return &pb.FailTaskResponse{}, nil
}

func (f *fakeEngine) DeferTask(_ context.Context, r *pb.DeferTaskRequest) (*pb.DeferTaskResponse, error) {
	f.reports <- r
	return &pb.DeferTaskResponse{}, nil
}

// start runs the worker against a fresh fake engine until the test ends.
func start(t *testing.T, handler Handler) *fakeEngine {
	t.Helper()
	engine := &fakeEngine{
		subscribed: make(chan *pb.SubscribeRequest, 4),
		commands:   make(chan *pb.WorkerCommand, 16),
		reports:    make(chan any, 16),
		dropStream: make(chan struct{}, 1),
	}
	listener := bufconn.Listen(1 << 20)
	server := grpc.NewServer()
	pb.RegisterExternalTaskWorkerServer(server, engine)
	go func() { _ = server.Serve(listener) }()

	conn, err := grpc.NewClient("passthrough:///bufnet",
		grpc.WithContextDialer(func(ctx context.Context, _ string) (net.Conn, error) { return listener.DialContext(ctx) }),
		grpc.WithTransportCredentials(insecure.NewCredentials()))
	if err != nil {
		t.Fatal(err)
	}

	ctx, cancel := context.WithCancel(context.Background())
	w := &Worker{
		Client:         pb.NewExternalTaskWorkerClient(conn),
		Name:           "test-worker",
		ReconnectDelay: 10 * time.Millisecond,
		Registrations: []Registration{{
			TaskType:    "go-greet",
			DisplayName: "Greet",
			Version:     "1.0.0",
			Handler:     handler,
		}},
	}
	var done sync.WaitGroup
	done.Add(1)
	go func() {
		defer done.Done()
		if err := w.Run(ctx); err != nil {
			t.Errorf("Run: %v", err)
		}
	}()
	t.Cleanup(func() {
		cancel()
		done.Wait()
		conn.Close()
		server.Stop()
	})
	return engine
}

func assign(token string, inputs string) *pb.WorkerCommand {
	return &pb.WorkerCommand{Command: &pb.WorkerCommand_Task{Task: &pb.TaskAssignment{
		TaskToken:          token,
		TaskType:           "go-greet",
		ActivityInstanceId: "ai-" + token,
		ActivityId:         "greet",
		InputsJson:         inputs,
	}}}
}

func receive[T any](t *testing.T, ch <-chan T) T {
	t.Helper()
	select {
	case v := <-ch:
		return v
	case <-time.After(5 * time.Second):
		t.Fatal("timed out")
		panic("unreachable")
	}
}

func TestSubscribeAnnouncesRegistrations(t *testing.T) {
	// Arrange
	engine := start(t, func(context.Context, Task) (map[string]any, error) { return nil, nil })

	// Act
	req := receive(t, engine.subscribed)

	// Assert
	if req.WorkerName != "test-worker" || len(req.TaskTypes) != 1 {
		t.Fatalf("unexpected subscribe request: %v", req)
	}
	if tt := req.TaskTypes[0]; tt.TaskType != "go-greet" || tt.GetDisplayName() != "Greet" || tt.GetVersion() != "1.0.0" {
		t.Fatalf("unexpected registration: %v", tt)
	}
}

func TestCompletesWithHandlerResult(t *testing.T) {
	// Arrange
	engine := start(t, func(_ context.Context, task Task) (map[string]any, error) {
		return map[string]any{"greeting": "Hello, " + task.Inputs["name"].(string) + "!", "key": task.ActivityInstanceID}, nil
	})
	receive(t, engine.subscribed)

	// Act
	engine.commands <- assign("t1", `{"name":"Ada"}`)
	report := receive(t, engine.reports)

	// Assert
	complete, ok := report.(*pb.CompleteTaskRequest)
	if !ok || complete.TaskToken != "t1" {
		t.Fatalf("expected CompleteTask for t1, got %#v", report)
	}
	var result map[string]any
	if err := json.Unmarshal([]byte(complete.ResultJson), &result); err != nil {
		t.Fatal(err)
	}
	if result["greeting"] != "Hello, Ada!" || result["key"] != "ai-t1" {
		t.Fatalf("unexpected result: %v", result)
	}
}

func TestBPMNErrorFailsWithItsCode(t *testing.T) {
	// Arrange
	engine := start(t, func(context.Context, Task) (map[string]any, error) {
		return nil, &BPMNError{Code: "GREET_REFUSED", Message: "no"}
	})
	receive(t, engine.subscribed)

	// Act
	engine.commands <- assign("t1", `{}`)
	report := receive(t, engine.reports)

	// Assert
	fail, ok := report.(*pb.FailTaskRequest)
	if !ok || fail.TaskToken != "t1" || fail.Code != "GREET_REFUSED" || fail.Message != "no" {
		t.Fatalf("expected FailTask GREET_REFUSED, got %#v", report)
	}
}

func TestOtherErrorsAndPanicsFailWithCode500(t *testing.T) {
	// Arrange
	engine := start(t, func(_ context.Context, task Task) (map[string]any, error) {
		if task.Inputs["panic"] == true {
			panic("boom")
		}
		return nil, errors.New("broken")
	})
	receive(t, engine.subscribed)

	// Act
	engine.commands <- assign("t1", `{}`)
	first := receive(t, engine.reports)
	engine.commands <- assign("t2", `{"panic":true}`)
	second := receive(t, engine.reports)

	// Assert
	for _, report := range []any{first, second} {
		if fail, ok := report.(*pb.FailTaskRequest); !ok || fail.Code != "500" {
			t.Fatalf("expected FailTask 500, got %#v", report)
		}
	}
}

func TestDeferredDefersTheTask(t *testing.T) {
	// Arrange
	engine := start(t, func(context.Context, Task) (map[string]any, error) { return nil, ErrDeferred })
	receive(t, engine.subscribed)

	// Act
	engine.commands <- assign("t1", `{}`)
	report := receive(t, engine.reports)

	// Assert
	if d, ok := report.(*pb.DeferTaskRequest); !ok || d.TaskToken != "t1" {
		t.Fatalf("expected DeferTask for t1, got %#v", report)
	}
}

func TestCancelledTaskIsNotReported(t *testing.T) {
	// Arrange
	started := make(chan struct{})
	engine := start(t, func(ctx context.Context, task Task) (map[string]any, error) {
		if task.ActivityInstanceID == "ai-slow" {
			close(started)
			<-ctx.Done()
			return nil, ctx.Err()
		}
		return map[string]any{}, nil
	})
	receive(t, engine.subscribed)
	engine.commands <- assign("slow", `{}`)
	receive(t, started)

	// Act
	engine.commands <- &pb.WorkerCommand{Command: &pb.WorkerCommand_Cancel{Cancel: &pb.TaskCancellation{TaskToken: "slow"}}}
	engine.commands <- assign("fast", `{}`)
	report := receive(t, engine.reports)

	// Assert: only the second task is reported.
	if c, ok := report.(*pb.CompleteTaskRequest); !ok || c.TaskToken != "fast" {
		t.Fatalf("expected CompleteTask for fast, got %#v", report)
	}
	select {
	case extra := <-engine.reports:
		t.Fatalf("cancelled task was reported: %#v", extra)
	case <-time.After(100 * time.Millisecond):
	}
}

func TestResubscribesWhenTheStreamDrops(t *testing.T) {
	// Arrange
	engine := start(t, func(context.Context, Task) (map[string]any, error) { return map[string]any{}, nil })
	receive(t, engine.subscribed)

	// Act
	engine.dropStream <- struct{}{}
	receive(t, engine.subscribed)
	engine.commands <- assign("t1", `{}`)

	// Assert
	if c, ok := receive(t, engine.reports).(*pb.CompleteTaskRequest); !ok || c.TaskToken != "t1" {
		t.Fatalf("expected CompleteTask after re-subscribing, got %#v", c)
	}
}

func TestCancellationRightAfterAssignmentIsNotLost(t *testing.T) {
	// Arrange: the handler finishes on its own after 2 s unless it is cancelled.
	engine := start(t, func(ctx context.Context, _ Task) (map[string]any, error) {
		select {
		case <-ctx.Done():
			return nil, ctx.Err()
		case <-time.After(2 * time.Second):
			return map[string]any{}, nil
		}
	})
	receive(t, engine.subscribed)

	// Act: the cancellation follows the assignment on the stream with no pause.
	engine.commands <- assign("t1", `{}`)
	engine.commands <- &pb.WorkerCommand{Command: &pb.WorkerCommand_Cancel{Cancel: &pb.TaskCancellation{TaskToken: "t1"}}}

	// Assert
	select {
	case report := <-engine.reports:
		t.Fatalf("cancelled task was reported: %#v", report)
	case <-time.After(3 * time.Second):
	}
}

func TestDuplicateTaskTypeIsRejected(t *testing.T) {
	// Arrange
	handler := func(context.Context, Task) (map[string]any, error) { return nil, nil }
	w := &Worker{
		Client: pb.NewExternalTaskWorkerClient(nil),
		Name:   "test-worker",
		Registrations: []Registration{
			{TaskType: "go-greet", Handler: handler},
			{TaskType: "go-greet", Handler: handler},
		},
	}

	// Act
	err := w.Run(context.Background())

	// Assert
	if err == nil {
		t.Fatal("expected an error for a task type registered twice")
	}
}
