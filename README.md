# Fleans plugins

Custom-task plugins for [Fleans](https://github.com/nightBaker/fleans), the BPMN workflow engine.
Each plugin ships as a NuGet package that a worker adds with one line. This repo's worker,
`ghcr.io/nightbaker/fleans-plugins`, runs all of them: it connects to the Fleans API over gRPC,
with no Orleans dependency. The engine itself bundles no plugins.

| Plugin | BPMN | NuGet | Host line | Guide |
|---|---|---|---|---|
| REST Caller | `<serviceTask type="rest-call">` | `Fleans.Plugins.RestCaller` | `builder.Services.AddRestCallerPlugin();` | [docs/rest-caller](docs/rest-caller/README.md) |
| Camunda 7 External Task | `<serviceTask type="camunda:<topic>">` | `Fleans.Plugins.CamundaExternalTask` | `builder.AddCamundaExternalTaskPlugin();` | [docs/camunda-external-task](docs/camunda-external-task/README.md) |
| JavaScript script tasks | `<scriptTask scriptFormat="javascript">` | `Fleans.Plugins.JavaScript` | `builder.Services.AddJavaScriptPlugin();` | [docs/javascript](docs/javascript/README.md) |

## Workers in other languages

A worker doesn't have to be .NET: any language with a gRPC client can implement custom tasks from
the protocol file. [`examples/go-worker`](examples/go-worker/README.md) is a runnable Go worker
(its own Go module and CI job, outside the .NET build and the image): it subscribes, runs tasks
concurrently, reports BPMN errors and re-subscribes after a dropped connection.

## Run the worker

Released images are published as `ghcr.io/nightbaker/fleans-plugins:<version>`; the worker serves
HTTP (the Camunda `/engine-rest` API, `/health`) on port 8080 and connects out to the engine. All it
needs from the engine is the URL of its API. With the
[engine compose bundle](https://nightbaker.github.io/fleans/guides/self-host-docker-compose/),
start the engine first with `COMPOSE_PROJECT_NAME=fleans` in `.env` (that names the
`fleans_default` network), then add a `docker-compose.override.yaml` next to the bundle's
`docker-compose.yaml`:

```yaml
services:
  fleans-plugins:
    image: ghcr.io/nightbaker/fleans-plugins:latest
    networks: [fleans_default]
    ports: ["8090:8080"]
    environment:
      Fleans__ExternalTaskWorker__EngineUrl: "http://fleans-core:8080"
      ConnectionStrings__camunda-external-tasks: "Host=postgres;Database=camunda_external_tasks;Username=postgres;Password=${POSTGRES_PASSWORD}"
    depends_on: [postgres]
networks:
  fleans_default:
    external: true
    name: fleans_default
```

and run `docker compose up -d` again. If you skip the engine-first step or the project name, it
fails with `network fleans_default declared as external, but could not be found`. The plugins
appear in the engine's custom-task catalog (`GET /custom-tasks`, the *Custom tasks* page and the
editor's plugin picker) once the worker has connected. Check the service name against your bundle.
The Helm chart runs this image with `plugins.enabled=true`.

| Setting | Default | Meaning |
|---|---|---|
| `Fleans__ExternalTaskWorker__EngineUrl` | *required* | The Fleans API base URL. |
| `Fleans__ExternalTaskWorker__ClientCredentials__TokenEndpoint` / `__ClientId` / `__ClientSecret` (`__Scope` optional) | — | For an API with authentication on: the host gets its bearer token from your identity provider with a client-credentials grant and renews it before it expires. All three are required once one is set. Also used for the Camunda plugin's REST calls. Keycloak setup and the roles it needs: [Tokens for the worker](#tokens-for-the-worker). |
| `Fleans__ExternalTaskWorker__AccessToken` | — | A fixed bearer token instead of `ClientCredentials` (not both: startup fails). It is not renewed, so the host stops working when it expires. |
| `Fleans__ExternalTaskWorker__UseGrpcWeb` | `true` | gRPC-Web over HTTP/1.1, which works against any API endpoint. `false` for HTTP/2 endpoints; the Camunda plugin's REST calls then use HTTP/2 too. |
| `Fleans__ExternalTaskWorker__MaxConcurrentTasks` | `32` | Tasks run at the same time in this process. |
| `RestCaller__AllowedHosts__0`, … / `RestCaller__AllowLoopback` / `RestCaller__AllowLinkLocal` / `RestCaller__AllowPrivateNetworks` | any host; loopback and link-local refused; private networks allowed | Which targets the REST Caller may reach: [docs/rest-caller](docs/rest-caller/README.md#which-targets-a-process-may-call). |
| `CamundaExternalTasks__BasicAuth__Username` / `__Password`, `CamundaExternalTasks__AllowAnonymous` | — | With `ClientCredentials` or `AccessToken` set, the Camunda plugin refuses to start without basic authentication on `/engine-rest` (or the explicit opt-out): [docs/camunda-external-task](docs/camunda-external-task/README.md). |
| `OTEL_EXPORTER_OTLP_ENDPOINT` (and the other standard `OTEL_*` variables) | — | Turns on OpenTelemetry export over OTLP: traces and ASP.NET Core / HttpClient / runtime metrics. `OTEL_SERVICE_NAME` defaults to `fleans-plugins`. See [Traces](#traces). |
| `Plugins__Enabled` | *all* | Comma-separated plugins to run: `rest-caller`, `camunda-external-task`, `javascript`. Unset runs every plugin; an unknown name fails startup. Use it to run one image as separate deployments — for example JavaScript on its own, hardened (see [docs/javascript](docs/javascript/README.md#run-the-worker)). |

### Traces

With `OTEL_EXPORTER_OTLP_ENDPOINT` set, every task a plugin runs is a `fleans.task.execute` span
(source `Fleans.ExternalTasks`), a child of the engine's `fleans.task.dispatch` span, so engine,
plugin and the plugin's outgoing calls (the REST Caller's HTTP request, for example) form one
trace. The span carries `fleans.process_id`, `fleans.process_version`, `fleans.task_type`,
`fleans.activity_id` and `fleans.process_instance_id`
([Fleans #1072](https://github.com/nightBaker/fleans/issues/1072)). The worker's own gRPC traffic to
the engine and `/health` are not traced. The task spans need plugins built on a
`Fleans.ExternalTasks.Sdk` that emits them (the release after 1.0.2-beta); until then the host
exports only HTTP spans and metrics.

### Tokens for the worker

With authentication on, Fleans checks which task types a token may run (Fleans
[#1168](https://github.com/nightBaker/fleans/issues/1168), *External-task workers* on the Fleans
authorization page). Give the host its own client-credentials client with the `worker` role and a
`fleans_task_types` claim that lists the task types of the plugins it runs:

| Plugin | Task type to grant | Role |
|---|---|---|
| `rest-caller` | `rest-call` | `worker` |
| `javascript` | `fleans.script.javascript` | `worker` |
| `camunda-external-task` | `camunda:*` | `operator`: the plugin reads variables and completes tasks over the Fleans REST API, which `worker` does not open |

For example, a host with `Plugins__Enabled=rest-caller,javascript` needs
`{"roles": ["worker"], "fleans_task_types": ["rest-call", "fleans.script.javascript"]}`. A
`Subscribe` with a task type outside the grant fails with `PermissionDenied`, and the host keeps
retrying. To keep `operator` away from the other plugins, run the Camunda plugin as its own
deployment with `Plugins__Enabled=camunda-external-task` and its own client. All replicas of one
deployment must use the same client, since a task can only be reported by the client it was sent to.

Let the host fetch that token itself rather than pasting one into `AccessToken`, which is not
renewed and stops working when it expires. In Keycloak, make the host a confidential client with
*Service accounts roles* on, give its service account the role and the `fleans_task_types` claim
above (plus the `fleans-api` audience and the roles mapper from the Fleans
[authorization page](https://nightbaker.github.io/fleans/reference/authorization/)), and set:

```bash
Fleans__ExternalTaskWorker__ClientCredentials__TokenEndpoint=https://keycloak.example.com/realms/fleans/protocol/openid-connect/token
Fleans__ExternalTaskWorker__ClientCredentials__ClientId=plugins-host
Fleans__ExternalTaskWorker__ClientCredentials__ClientSecret=<client secret>
```

The host renews the token 30 s before it expires. Plugins 1.0.1-beta and earlier take only a
fixed `Fleans__ExternalTaskWorker__AccessToken`.

Delivery is at-least-once: a task can run again after a dropped connection or a timeout, which is
why a plugin keys side effects by the activity instance id. A task whose type has no connected
worker waits for one within the engine's stream delivery window. Each plugin's own settings are in
its guide; the Camunda plugin's database connection string is required whenever that plugin runs
— even if you only use the REST Caller — unless `Plugins__Enabled` leaves it out (its database is
created at startup and can live on the engine's PostgreSQL server).

To write your own plugin, see
[Writing custom tasks](https://nightbaker.github.io/fleans/guides/writing-custom-tasks/),
[External workers](https://nightbaker.github.io/fleans/guides/external-workers/) and the
[fleans-custom-worker-example](https://github.com/nightBaker/fleans-custom-worker-example) template.

## Build & test

```bash
dotnet build
dotnet test                         # PostgreSQL tests run with FLEANS_PG_TESTS=1 (Docker required)
docker build -t fleans-plugins .
```

`FleansVersion` in `Directory.Build.props` pins the `Fleans.ExternalTasks.Sdk` package every plugin compiles
against; bump it after each Fleans release (a stable plugin can't depend on a prerelease).

## Releasing

All plugins share one version. Push a tag `v<version>` that matches `VersionPrefix`/`VersionSuffix`
in `Directory.Build.props`. `release.yml` runs the tests, publishes every NuGet package and the
worker image to `ghcr.io/nightbaker/fleans-plugins`, then creates the GitHub Release (notes generated from the
merged PRs, the `.nupkg` files attached; a version with a suffix such as `-rc.1` is marked as a
pre-release).

NuGet uses [Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing),
so there is no API key secret. On nuget.org, the `nightBaker` account needs a Trusted Publishing
policy with Repository Owner `nightBaker`, Repository `fleans-plugins` and Workflow File
`release.yml`.

## History

The Camunda plugin was developed in `nightBaker/fleans-camunda-external-task` and the REST Caller
in `nightBaker/fleans` (`src/Fleans/Fleans.Plugins.RestCaller`); both histories are preserved here.

## License

[PolyForm Internal Use License 1.0.0](LICENSE), the same as Fleans.
