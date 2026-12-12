# Go external-task worker example

A Fleans custom task written in Go. The worker connects to the Fleans API over native gRPC,
announces the task type `go-greet` and answers every `<serviceTask type="go-greet">`: it reads the
`name` input and returns `{"greeting": "Hello, <name>!"}`, or fails with the BPMN error
`GREET_REFUSED` when the name is `nobody`.

It is an example, not a package: there is no Go SDK. Copy the `worker` package into your own module
as a starting point. The protocol is
[`external_task_worker.proto`](https://github.com/nightBaker/fleans/blob/main/src/Fleans/Fleans.ExternalTasks.Sdk/Protos/external_task_worker.proto),
and the delivery contract is in Fleans'
[External Workers guide](https://nightbaker.github.io/fleans/guides/external-workers/).

| Path | What it is |
|---|---|
| `proto/external_task_worker.proto` | Copy of the Fleans protocol, matching `FleansVersion` in `Directory.Build.props` (CI checks) |
| `internal/externaltasksv1/` | Code generated from it by `./generate.sh` (committed, so `go run .` needs no `protoc`) |
| `worker/` | The worker loop: subscribe, run tasks concurrently, report, cancel, re-subscribe |
| `greet.go` | The `go-greet` handler and its registration (display name, category, version, typed input) |
| `main.go` | Configuration from environment variables, connection, shutdown on Ctrl+C / SIGTERM |
| `bpmn/go-greet.bpmn` | A process that runs the task, with an error boundary for `GREET_REFUSED` |

## Run it

Go 1.26 or later.

### 1. Reach the API's HTTP/2 port

Native gRPC over cleartext needs an HTTP/2 endpoint (h2c). Port 8080 of the API image serves
HTTP/1.1 (REST, gRPC-Web), so the image also serves h2c on port **8082**
(`Fleans__Grpc__H2cPort`, from the Fleans release after 1.0.2-beta). The
[engine compose bundle](https://nightbaker.github.io/fleans/guides/self-host-docker-compose/)
publishes it as `localhost:8082`, and the Helm chart as the `grpc` port of the `fleans-core`
Service. Nothing to configure: use `http://localhost:8082` below.

With TLS on the API (or a TLS-terminating proxy that speaks HTTP/2 to it), use an `https://` URL
instead. gRPC-Web, which the .NET SDK uses by default, is not implemented in this example.

<details>
<summary>Fleans 1.0.2-beta and earlier: add the h2c endpoint yourself</summary>

Those images have no port 8082. Add a second, HTTP/2-only Kestrel endpoint in a
`docker-compose.override.yaml` next to the bundle's `docker-compose.yaml` and run
`docker compose up -d`. Endpoints from configuration replace `HTTP_PORTS`, so the REST endpoint is
named again, on the bundle's `FLEANS_CORE_PORT`:

```yaml
services:
  fleans-core:
    environment:
      Kestrel__Endpoints__http__Url: "http://+:${FLEANS_CORE_PORT:-8080}"
      Kestrel__Endpoints__grpc__Url: "http://+:8082"
      Kestrel__Endpoints__grpc__Protocols: "Http2"
    ports:
      - "127.0.0.1:8082:8082"
```

Delete the override when you upgrade: its `8082` mapping collides with the bundle's own, and
`docker compose up` fails with "port is already allocated".

</details>

### 2. Start the worker

```bash
cd examples/go-worker
FLEANS_ENGINE_URL=http://localhost:8082 go run .
```

| Variable | Default | Meaning |
|---|---|---|
| `FLEANS_ENGINE_URL` | *required* | `http://host:8082` for the API's h2c port, `https://host:port` for TLS. |
| `FLEANS_ACCESS_TOKEN` | — | Bearer token for an API with authentication on. It needs the `worker` role and a `fleans_task_types` grant for `go-greet` ([External-task workers](https://nightbaker.github.io/fleans/reference/authorization/#external-task-workers)). It is not renewed; a real worker gets one with a client-credentials grant and renews it. Over `http://` it is sent in clear text, so use it there only locally. |
| `FLEANS_WORKER_NAME` | `go-worker-<host>-<pid>` | Shown in the custom-task catalog; unique per process. |
| `FLEANS_MAX_CONCURRENT_TASKS` | `32` | Tasks run at the same time; further assignments wait in the process. |

Once it is connected, `go-greet` appears in the engine's custom-task catalog
(`GET /custom-tasks/go-greet`, the *Custom tasks* page and the editor's plugin picker) with a typed
`Name` input.

### 3. Run the process

The deploy and start calls go to the API's REST port (`8081` in the compose bundle):

```bash
jq -n --rawfile x bpmn/go-greet.bpmn '{BpmnXml: $x}' |
  curl -s -X POST http://localhost:8081/Definitions/deploy -H 'Content-Type: application/json' -d @-

curl -s -X POST http://localhost:8081/Execution/start -H 'Content-Type: application/json' \
  -d '{"WorkflowId": "go-greet-example", "Variables": {"name": "Ada"}}'
```

The instance ends at *Greeted* with `greeting = "Hello, Ada!"`
(`GET /Instances/{workflowInstanceId}/state`). Start one with `"name": "nobody"` and it ends at
*Not greeted* through the error boundary.

## How the loop works

`worker.Worker.Run` follows the protocol's contract:

- **One `Subscribe` stream per process** for every registered task type. When it ends, the worker
  subscribes again after 5 s. The engine sends a heartbeat every
  `Fleans:ExternalTasks:HeartbeatInterval` (15 s by default), so a stream silent for `IdleTimeout`
  (60 s) is treated as dead and re-opened. If you raise the engine's interval, raise `IdleTimeout`
  well above it, or the worker drops the stream, and its running tasks, between heartbeats.
- **Each assignment runs on its own goroutine**, at most `MaxConcurrentTasks` at once. Waiting for a
  slot never blocks the stream, so cancellations still arrive.
- **Exactly one report per task**: the handler's result → `CompleteTask`; a `*worker.BPMNError` →
  `FailTask` with its code (an error boundary catches it); `worker.ErrDeferred` → `DeferTask` (the
  outcome comes later over REST); any other error or a panic → `FailTask` with code `500`. A
  transient gRPC error is retried three times; `FailedPrecondition` means the engine no longer waits
  for the task and is not retried.
- **Cancellation is not a failure.** A `TaskCancellation`, a dropped stream or shutdown cancels the
  handler's `context.Context`, and the task is not reported: the engine delivers it again.
- **Delivery is at least once**, so a handler with side effects keys them on
  `Task.ActivityInstanceID`, which stays the same across redeliveries.

To add a task type, write a `worker.Handler` and add a `worker.Registration` to
`Registrations` in `main.go`. `Parameters` gives the editor typed inputs and makes them a contract
the engine checks; `AllVariables` or `VariableNames` choose which workflow variables arrive in
`Task.Variables` (none by default; input mappings always arrive in `Task.Inputs`).

## Develop

```bash
go vet ./... && go test -race ./...
```

The tests run the worker against an in-memory gRPC server. When `FleansVersion` is bumped and the
protocol changed, CI fails on the copied `.proto`: copy the new file from the Fleans tag into
`proto/` and run `./generate.sh` (it lists the `protoc` and plugin versions to install).
