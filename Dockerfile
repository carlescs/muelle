FROM --platform=$BUILDPLATFORM golang:1.26-alpine AS build
ARG TARGETOS TARGETARCH
WORKDIR /src
COPY go.mod go.sum ./
RUN go mod download
COPY cmd ./cmd
COPY internal ./internal
RUN CGO_ENABLED=0 GOOS=$TARGETOS GOARCH=$TARGETARCH go build -trimpath -ldflags="-s -w" -o /muelle ./cmd/muelle

# El cliente 27 habla con el Docker antiguo de Container Manager (20.10 y 24).
# Ya incluye git y Compose. No subas de versión sin comprobar la API mínima que admite.
FROM docker:27-cli
COPY --from=build /muelle /usr/local/bin/muelle
EXPOSE 8080 8081
HEALTHCHECK --interval=30s --timeout=5s CMD ["muelle", "healthcheck"]
ENTRYPOINT ["muelle"]
