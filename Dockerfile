FROM --platform=$BUILDPLATFORM golang:1.26-alpine@sha256:4d2cf55d41880773be5cf6ad35fbdd53d3555d44e476a7892594482eac973bbe AS build
ARG TARGETOS TARGETARCH
WORKDIR /src
COPY go.mod go.sum ./
RUN go mod download
COPY cmd ./cmd
COPY internal ./internal
RUN CGO_ENABLED=0 GOOS=$TARGETOS GOARCH=$TARGETARCH go build -trimpath -ldflags="-s -w" -o /muelle ./cmd/muelle

# Ya incluye git y Compose. Probado con el Docker antiguo de Container Manager (20.10 y 24):
# no subas de versión mayor sin volver a comprobarlo. Compose debe ser al menos 2.40.2
# (CVE-2025-62725). Dependabot actualiza el digest.
FROM docker:29-cli@sha256:cc8dfc3346c62e18fef4a763004e6a4a09edbe23c2796b5a531bc416fea27439
COPY --from=build /muelle /usr/local/bin/muelle
EXPOSE 8080 8081
HEALTHCHECK --interval=30s --timeout=5s CMD ["muelle", "healthcheck"]
ENTRYPOINT ["muelle"]
