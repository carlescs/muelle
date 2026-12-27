# Con AOT el programa se compila para la arquitectura del equipo que construye la imagen. CI
# construye cada una en un equipo de la suya y las publica juntas.
FROM mcr.microsoft.com/dotnet/sdk:11.0-alpine3.25-aot@sha256:cf4533e9e03cfa84e35fde9aebbea89f34744efe16495e78362c1aafb2d00348 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src ./src
# Al lado del programa queda libsodium, que comprueba las llaves de acceso Ed25519.
RUN dotnet publish src/Muelle -c Release -o /muelle && rm -f /muelle/*.dbg /muelle/*.pdb

# Ya incluye git y Compose. Probado con el Docker antiguo de Container Manager (20.10 y 24):
# no subas de versión mayor sin volver a comprobarlo. Compose debe ser al menos 2.40.2
# (CVE-2025-62725). Dependabot actualiza el digest.
FROM docker:29-cli@sha256:cc8dfc3346c62e18fef4a763004e6a4a09edbe23c2796b5a531bc416fea27439
# Las zonas horarias, para que TZ valga en los registros.
COPY --from=build /usr/share/zoneinfo /usr/share/zoneinfo
COPY --from=build /muelle /opt/muelle
RUN ln -s /opt/muelle/muelle /usr/local/bin/muelle
EXPOSE 8080 8081
HEALTHCHECK --interval=30s --timeout=5s CMD ["muelle", "healthcheck"]
ENTRYPOINT ["muelle"]
