# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

Muelle despliega stacks de Docker Compose desde Git en un único host (un NAS Synology). Es un programa de .NET 11 compilado con AOT, con la web incrustada, más PostgreSQL. El `README.md` describe el comportamiento de cara al usuario: actualízalo si lo cambias.

Todo está en español: comentarios, mensajes de error, textos de la interfaz, README y commits (`feat:`, `fix:`, `test:`…). Los identificadores de C# van en inglés.

## Órdenes

```bash
dotnet build Muelle.slnx                              # los avisos son errores, también los de AOT
dotnet format Muelle.slnx --verify-no-changes         # lo exige CI; sin la opción, lo corrige
dotnet test --solution Muelle.slnx
dotnet test --solution Muelle.slnx --filter-method Muelle.Tests.StoreTests.RestartRecovery
dotnet publish src/Muelle -c Release -o /tmp/muelle   # el programa con AOT; necesita clang
cd web && npm ci --ignore-scripts && npm run build    # regenera src/Muelle.Server/static/
cd web && npm test && npm run format                  # pruebas (Vitest) y formato (Prettier) de la interfaz
```

- Muchas pruebas necesitan PostgreSQL. Sin `MUELLE_TEST_DATABASE_URL`, `Testkit/Postgres.cs` arranca uno con Docker; cada prueba usa su propio esquema.
- Los despliegues reales (`RealDockerTests.cs`) salen como omitidos si no hay Docker, y se quitan con `--filter-not-trait Category=Docker`. CI sí los ejecuta.
- Las pruebas corren con JIT. Lo que solo falla con AOT lo detecta `AppTests.Serves` con `MUELLE_TEST_BINARY` apuntando al programa publicado, a `tests/imagen.sh` o a `tests/imagen-nucleo-antiguo.sh`; CI lo hace con la imagen de cada arquitectura.
- `src/Muelle.Server/static/` es generado, pero va en el repositorio. No lo edites: cambia `web/`, regenéralo y súbelo; CI falla si no coincide.
- Los commits siguen Conventional Commits y deciden la versión que se publica al llegar a `main` (`.github/version.sh`): `feat:` sube la menor, `fix:`, `perf:` y `revert:` el parche, y `!` o un pie `BREAKING CHANGE:` la mayor. CI rechaza en los pull requests los que no siguen el formato. No crees los tags a mano.
- CI también busca vulnerabilidades en los paquetes de NuGet y, en los pull requests, el control de calidad de Lydius.

## Arquitectura

Un proyecto por capa en `src/`, con las dependencias en un solo sentido: `Server` → `Deploy` → `Store`, `Git`, `Docker` → `Model`. `src/Muelle/App.cs` lo conecta todo y lanza la cola (`DeployEngine.WorkAsync`), el sondeo de Git (`PollAsync`), la vigilancia de contenedores (`WatchContainersAsync`), los avisos (`Notifier.RunAsync`), la actualización del propio Muelle (`SelfUpdater.RunAsync`) y dos servidores HTTP: la interfaz en 8080 y los webhooks en 8081, separados para poder publicar solo los segundos.

**AOT.** No hay reflexión. Todo lo que se lee o escribe en JSON tiene que estar en un `JsonSerializerContext` (`ServerJson`, `DockerJson`…) y las rutas usan `RequestDelegate`, no lambdas con parámetros enlazados. Al lado del programa va `libsodium.so`, que usa Fido2 para Ed25519.

**Estado (`Store`).** Todo `State` (repos, stacks, despliegues) vive en memoria; PostgreSQL es la copia persistente. Se lee con `Snapshot()`, que devuelve una copia, y se cambia solo dentro de `UpdateAsync(state => …)`, que guarda las diferencias en una transacción y publica el evento `state`. La función de `UpdateAsync` puede ejecutarse dos veces (reintento si `meta.revision` no coincide), así que no debe tener efectos externos. Un campo persistente nuevo requiere una migración y tocar `LoadAsync` y `SaveAsync` en `Postgres.cs`. Los usuarios y sesiones van aparte: `Auth` consulta la base de datos directamente.

**Secretos.** `Postgres.cs` los cifra y descifra con `SecretBox`; en memoria están sin cifrar. Una columna nueva con un secreto pasa por `box.Seal` y `Open` con su propio sitio (`"tabla.columna clave"`) y se añade a `ForgetSecretsAsync`. La clave es `<datos>/clave-secretos`, y `meta.key_check` dice si la base de datos está cifrada y con cuál. Nunca crees otra clave si `key_check` no está vacío.

**Migraciones.** `src/Muelle.Store/migrations/*.sql` se aplican por orden de nombre y la versión es su posición en la lista. Añade ficheros al final; no edites los publicados.

**Despliegue (`Deploy`).** Botón, webhooks y sondeo acaban en `State.Enqueue`: hay como mucho un despliegue en cola por stack (el nuevo sustituye al anterior y hereda su tag) y se ejecutan de uno en uno. `DeployEngine` descarga el commit, lo extrae en `<datos>/stacks/<nombre>`, escribe un override de Compose, ejecuta `pull` y `up`, espera a que los contenedores estén sanos y guarda sus imágenes fijadas, que son las que usa la vuelta atrás.
- El sondeo decide qué redesplegar comparando el hash del árbol Git de la carpeta del stack (`HeadTree`), no el commit.
- El override añade la etiqueta `muelle.config` con el hash de los ficheros montados, porque Compose no recrea el contenedor si solo cambia su contenido.
- Los servicios con la etiqueta `muelle.rolling`, o elegidos en la web (`Stack.Rolling`; la etiqueta tiene prioridad), pasan antes por `Rolling.cs`, que usa `--dry-run` para saber qué recrearía Compose. Después se ejecuta el `up` normal.
- Con `Stack.AutoRollback`, `SaveResultAsync` encola la vuelta atrás en la misma transacción que guarda el fallo, solo si `halfway` indica que se llegó a tocar los contenedores.
- `Deployment.Deployed` anota cómo quedó cada servicio; `Drift.cs` lo compara con los contenedores para decir qué se ha cambiado fuera de Muelle. Su hash sale de las variables de entorno: `HttpServer.View` lo quita de las respuestas. Tras el `up`, `RestoreAsync` recrea los contenedores cambiados que Compose da por buenos.
- `PreviewAsync` trabaja en `<datos>/check` y no debe tocar los contenedores.

**Programas externos.** `Git` y `Docker` llaman a los ejecutables, no a bibliotecas. Su entorno es la lista cerrada de `Commands`, para que las variables de Muelle no entren en la interpolación de Compose. La salida de `Compose.ConfigAsync` contiene secretos: no la registres.

**HTTP (`Server`).** Las rutas están en `HttpServer.UI`, cada una con su rol mínimo. Los handlers devuelven el objeto que se responde en JSON. Solo los `UserError` (`UserError.Invalid`, `UserError.NotFound`…) llegan al usuario con su mensaje; cualquier otra excepción se registra y se responde como 500 genérico.

**Telemetría.** `Muelle.Telemetry` envía trazas, métricas y registro por OTLP según `State.Telemetry`; `TelemetryExporter.Refresh()` aplica los cambios sin reiniciar. El resto del código no depende de OpenTelemetry: usa `Tracing` y `Log`, de `Muelle.Common`. Todo lo que pasa por `Log.Print` y `Log.Warn` sale del equipo; lo que contenga un secreto va con `Log.PrintSecret`. No pongas en las trazas argumentos ni salida de programas. Las rutas que solo harían ruido llaman a `Tracing.Discard()`.

**Pull requests.** `UpdateChecker.ProposeAsync` (`PullRequests.cs`) cambia el tag de una imagen con la API de GitHub y el token del repositorio, sin tocar la copia local ni la rama desplegada. Solo cambia las líneas `image:` iguales a la imagen en marcha o, si la sacan de una variable, su valor en el `.env` del repositorio (`ImageChange.cs`); ante la duda, falla y lo explica. No guarda nada: si el PR ya existe, lo encuentra por el nombre de la rama.

**Actualización de Muelle.** `SelfUpdater` (`Muelle.Updates`) pausa los despliegues, descarga la imagen, copia las tablas (`StateStore.BackupAsync`) y arranca un contenedor auxiliar con la imagen antigua, que ejecuta `muelle replace` (`Replacement`): cambia el contenedor con Compose y, si no responde, vuelve atrás. El resultado lo recoge el Muelle que quede.
- Se coordinan con `<datos>/self-update.json`, no con la base de datos: el auxiliar no tiene red. Desde `Replacing` hasta que termina solo escribe él. Lo leen versiones distintas de Muelle: no quites ni renombres campos ni fases.
- Las tablas copiadas solo se recuperan en la fase `Reverting`; en cualquier otro caso se perdería lo hecho con la versión nueva.
- Una tabla nueva se añade a `StateStore.Tables`. Las migraciones solo deben crear o cambiar tablas: la vuelta atrás no deshace tipos ni funciones.
- La imagen antigua se etiqueta antes de descargar la nueva: con containerd, Docker borra la que se queda sin tag.

**Avisos.** `Notifier` (`Muelle.Notifications`) no lo llama nadie al desplegar: observa `EventHub` y compara el estado guardado con lo que ya ha visto. La dirección de los avisos funciona como una contraseña: no la registres ni la pongas en las trazas (por eso `Sender` tiene `ActivityHeadersPropagator = null`). Los pendientes están solo en memoria; `Stack.Announced` guarda las imágenes nuevas ya avisadas.

**Tiempo real.** `EventHub` y `/api/events` (SSE) avisan solo de qué ha cambiado (`state`, `containers:<stack>`, `log:<id>`), nunca del contenido: la web lo pide a la API, que comprueba permisos. Sin conexión, sondea.

**Interfaz.** `web/` es una aplicación de Angular 22 sin zone.js, con señales; `core/` tiene los servicios, `shared/` lo común y cada página su carpeta. Nombres, commits y logs son texto ajeno: nada de `innerHTML`.
- La CSP solo admite recursos propios y no permite scripts ni estilos en línea. Por eso los componentes no llevan `styles` ni `styleUrl`: todo va en `src/styles.css` o en clases de Tailwind.
- Los datos que se muestran se piden con `httpResource`; las acciones usan `Api`. `Live.follow` recarga un recurso cuando llega su aviso y `lastValue` conserva lo que se veía si la recarga falla.
- Los formularios son Signal Forms y se envían con `submission()`, que guarda aparte el error del servidor: entre los del formulario impediría reintentar. Los botones que trabajan usan `[appAction]`.
- En `linkedSignal`, `source` tiene que ser una señal o un `computed`: con una función, cualquier cambio de lo que lee reinicia el valor.
- Las páginas no se cargan por separado, para que una pestaña abierta siga funcionando al actualizar Muelle.

## Pruebas

Todas están en `tests/Muelle.Tests` (xUnit v3) y heredan de `Test`, que limpia al terminar lo que se apunta con `Cleanup`. `Fixture.CreateAsync` da un motor completo con un repositorio Git local y los stacks indicados (`muelletest-web` usa la carpeta `web`), y `Site` hace de navegador. `FakeDockerAsync` pone por delante un `docker` falso hecho con un script, para provocar fallos sin Docker. xUnit ejecuta las clases a la vez: no cambies el entorno del proceso y pon cada prueba lenta con Docker real en su clase.

## Restricciones

- El núcleo del NAS puede ser antiguo (4.4): no uses opciones de .NET que necesiten uno posterior, como `ProcessStartInfo.InheritedHandles`. `tests/imagen-nucleo-antiguo.sh` lo simula.
- La imagen base `docker:29-cli` está probada con el Docker antiguo de Container Manager (20.10 y 24): no subas de versión mayor sin comprobarlo.
- `MUELLE_DATA_DIR` debe tener la misma ruta dentro y fuera del contenedor, o los volúmenes relativos apuntarían a otra carpeta del NAS.
