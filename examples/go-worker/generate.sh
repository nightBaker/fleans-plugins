#!/usr/bin/env bash
# Regenerates internal/externaltasksv1 from proto/external_task_worker.proto.
# Needs protoc and the two Go plugins on PATH, at the versions CI uses:
#   protoc v33.2 (https://github.com/protocolbuffers/protobuf/releases)
#   go install google.golang.org/protobuf/cmd/protoc-gen-go@v1.36.12
#   go install google.golang.org/grpc/cmd/protoc-gen-go-grpc@v1.6.2
# The .proto is a byte-for-byte copy of Fleans' file, so the Go package is set here (M option)
# rather than with a go_package line in it.
set -euo pipefail
cd "$(dirname "$0")"
pkg=github.com/nightBaker/fleans-plugins/examples/go-worker/internal/externaltasksv1
protoc -I proto \
  --go_out=internal/externaltasksv1 --go_opt=paths=source_relative --go_opt=Mexternal_task_worker.proto=$pkg \
  --go-grpc_out=internal/externaltasksv1 --go-grpc_opt=paths=source_relative --go-grpc_opt=Mexternal_task_worker.proto=$pkg \
  external_task_worker.proto
