FROM --platform=$BUILDPLATFORM golang:1.27-alpine@sha256:8a75a689dd0c842764e6df05ff6d8a06fd2c2824f3668352f747bef28e6b39fa AS build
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
