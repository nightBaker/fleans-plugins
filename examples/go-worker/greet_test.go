package main

import (
	"context"
	"errors"
	"testing"

	"github.com/nightBaker/fleans-plugins/examples/go-worker/worker"
)

func TestGreet(t *testing.T) {
	// Arrange
	task := worker.Task{Inputs: map[string]any{"name": " Ada "}}

	// Act
	result, err := greet(context.Background(), task)

	// Assert
	if err != nil || result["greeting"] != "Hello, Ada!" {
		t.Fatalf("got %v, %v", result, err)
	}
}

func TestGreetNobodyIsABPMNError(t *testing.T) {
	// Arrange
	task := worker.Task{Inputs: map[string]any{"name": "Nobody"}}

	// Act
	_, err := greet(context.Background(), task)

	// Assert
	var bpmnErr *worker.BPMNError
	if !errors.As(err, &bpmnErr) || bpmnErr.Code != "GREET_REFUSED" {
		t.Fatalf("expected GREET_REFUSED, got %v", err)
	}
}

func TestGreetWithoutNameFails(t *testing.T) {
	// Arrange
	task := worker.Task{Inputs: map[string]any{}}

	// Act
	_, err := greet(context.Background(), task)

	// Assert
	var bpmnErr *worker.BPMNError
	if err == nil || errors.As(err, &bpmnErr) {
		t.Fatalf("expected a plain error, got %v", err)
	}
}
