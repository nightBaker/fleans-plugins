package main

import (
	"context"
	"fmt"
	"strings"

	pb "github.com/nightBaker/fleans-plugins/examples/go-worker/internal/externaltasksv1"
	"github.com/nightBaker/fleans-plugins/examples/go-worker/worker"
)

// greetTaskType is the <serviceTask type="..."> this example implements.
const greetTaskType = "go-greet"

// greetRegistration announces the task to the engine: it shows up in the custom-task catalog and in
// the editor's plugin picker with a typed "name" input, and the engine checks a task's inputs
// against these parameters before sending it.
func greetRegistration() worker.Registration {
	return worker.Registration{
		TaskType:    greetTaskType,
		DisplayName: "Greet (Go example)",
		Category:    "Examples",
		Version:     "1.0.0",
		Parameters: []*pb.ParameterSpec{
			{
				Name:        "name",
				DisplayName: ptr("Name"),
				Type:        pb.ParameterType_PARAMETER_TYPE_STRING,
				Required:    true,
				Description: ptr("Who to greet. \"nobody\" fails the task with BPMN error GREET_REFUSED."),
			},
		},
		Handler: greet,
	}
}

// greet returns {"greeting": "Hello, <name>!"}. A task with no output mappings merges that into the
// workflow scope. It has no external side effects, so a redelivery is harmless; a handler that has
// them keys them on task.ActivityInstanceID.
func greet(ctx context.Context, task worker.Task) (map[string]any, error) {
	name, _ := task.Inputs["name"].(string)
	name = strings.TrimSpace(name)
	switch {
	case name == "":
		return nil, fmt.Errorf("input %q is missing or not a string", "name") // fails with code "500"
	case strings.EqualFold(name, "nobody"):
		// Caught by an error boundary event with errorCode="GREET_REFUSED".
		return nil, &worker.BPMNError{Code: "GREET_REFUSED", Message: "refusing to greet nobody"}
	}
	if err := ctx.Err(); err != nil {
		return nil, err // the engine stopped waiting: give up, the task is not reported
	}
	return map[string]any{"greeting": fmt.Sprintf("Hello, %s!", name)}, nil
}

func ptr[T any](v T) *T { return &v }
