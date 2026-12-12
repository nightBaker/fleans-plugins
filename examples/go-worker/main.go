// Command go-worker is an example Fleans external-task worker written in Go. It connects to the
// Fleans API over native gRPC, announces the "go-greet" task type and answers every task of it.
//
// Configuration (environment variables):
//
//	FLEANS_ENGINE_URL            required; http://host:port (h2c, an HTTP/2-only endpoint) or https://host:port
//	FLEANS_ACCESS_TOKEN          bearer token, for an API with authentication on
//	FLEANS_WORKER_NAME           default "go-worker-<host>-<pid>"
//	FLEANS_MAX_CONCURRENT_TASKS  default 32
package main

import (
	"context"
	"crypto/tls"
	"errors"
	"fmt"
	"log/slog"
	"net"
	"net/url"
	"os"
	"os/signal"
	"strconv"
	"syscall"

	pb "github.com/nightBaker/fleans-plugins/examples/go-worker/internal/externaltasksv1"
	"github.com/nightBaker/fleans-plugins/examples/go-worker/worker"
	"google.golang.org/grpc"
	"google.golang.org/grpc/credentials"
	"google.golang.org/grpc/credentials/insecure"
)

func main() {
	logger := slog.New(slog.NewTextHandler(os.Stderr, nil))
	if err := run(logger); err != nil {
		logger.Error("worker stopped", "error", err)
		os.Exit(1)
	}
}

func run(logger *slog.Logger) error {
	engine, err := url.Parse(os.Getenv("FLEANS_ENGINE_URL"))
	if err != nil || engine.Host == "" || (engine.Scheme != "http" && engine.Scheme != "https") {
		return errors.New("FLEANS_ENGINE_URL must be an http:// or https:// URL, e.g. http://localhost:8082")
	}
	maxConcurrent := 32
	if v := os.Getenv("FLEANS_MAX_CONCURRENT_TASKS"); v != "" {
		if maxConcurrent, err = strconv.Atoi(v); err != nil || maxConcurrent <= 0 {
			return fmt.Errorf("FLEANS_MAX_CONCURRENT_TASKS must be a positive integer, got %q", v)
		}
	}
	name := os.Getenv("FLEANS_WORKER_NAME")
	if name == "" {
		host, _ := os.Hostname()
		name = fmt.Sprintf("go-worker-%s-%d", host, os.Getpid())
	}

	options := []grpc.DialOption{}
	if engine.Scheme == "https" {
		options = append(options, grpc.WithTransportCredentials(credentials.NewTLS(&tls.Config{MinVersion: tls.VersionTLS12})))
	} else {
		// Cleartext native gRPC needs an HTTP/2-only endpoint (h2c); see the README.
		options = append(options, grpc.WithTransportCredentials(insecure.NewCredentials()))
	}
	if token := os.Getenv("FLEANS_ACCESS_TOKEN"); token != "" {
		options = append(options, grpc.WithPerRPCCredentials(bearer{token: token, secure: engine.Scheme == "https"}))
	}
	port := engine.Port()
	if port == "" {
		port = map[string]string{"http": "80", "https": "443"}[engine.Scheme]
	}
	conn, err := grpc.NewClient(net.JoinHostPort(engine.Hostname(), port), options...)
	if err != nil {
		return err
	}
	defer conn.Close()

	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()

	w := &worker.Worker{
		Client:             pb.NewExternalTaskWorkerClient(conn),
		Name:               name,
		Registrations:      []worker.Registration{greetRegistration()},
		MaxConcurrentTasks: maxConcurrent,
		Logger:             logger,
	}
	logger.Info("starting", "engine", engine.String(), "worker", name)
	return w.Run(ctx)
}

// bearer sends "authorization: Bearer <token>" with every call. The token is not renewed: get a new
// one from your identity provider (client-credentials grant) before it expires.
type bearer struct {
	token  string
	secure bool
}

func (b bearer) GetRequestMetadata(context.Context, ...string) (map[string]string, error) {
	return map[string]string{"authorization": "Bearer " + b.token}, nil
}

// RequireTransportSecurity allows a token over h2c only for local development; use https:// in
// production so the token is not sent in clear text.
func (b bearer) RequireTransportSecurity() bool { return b.secure }
