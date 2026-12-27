# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

Muelle despliega stacks de Docker Compose desde Git en un único host (un NAS Synology). Es un binario de Go con la web incrustada, más PostgreSQL. El `README.md` describe el comportamiento de cara al usuario: actualízalo si lo cambias.

Todo está en español: comentarios, mensajes de error, textos de la interfaz, README y commits (`feat:`, `fix:`, `test:`…). Los identificadores de Go van en inglés.

## Órdenes

```bash
go build ./cmd/muelle
go vet ./... && gofmt -l .        # CI exige que gofmt no liste nada
go test ./...                     # CI añade -race
go test ./internal/store -run '^TestRestartRecovery$' -v
cd web && npm ci --ignore-scripts && npm run build    # regenera internal/server/static/style.css
```

- Las pruebas de `cmd/muelle`, `deploy`, `server` y `store` necesitan PostgreSQL, **también con `-short`**. Sin `MUELLE_TEST_DATABASE_URL`, `testkit` arranca uno con Docker; cada prueba usa su propio esquema.
- Los despliegues reales (`internal/deploy/docker_test.go`) se omiten sin avisar si no hay Docker o con `-short`: que `go test` pase sin Docker no los cubre. CI sí los ejecuta.
- `style.css` de `static/` es generado, pero va en el repositorio. Regenéralo y súbelo si cambias `web/style.css` o las clases de `index.html` o `app.js`; CI falla si no coincide.
- Los commits siguen Conventional Commits y deciden la versión que se publica al llegar a `main` (`.github/version.sh`): `feat:` sube la menor, `fix:`, `perf:` y `revert:` el parche, y `!` o un pie `BREAKING CHANGE:` la mayor. CI rechaza en los pull requests los que no siguen el formato. No crees los tags a mano.
- CI también ejecuta govulncheck y, en los pull requests, el control de calidad de Lydius.

## Arquitectura

Dependencias en un solo sentido: `server` → `deploy` → `store`, `git`, `docker` → `model`. `cmd/muelle/main.go` lo conecta todo y lanza la cola (`Engine.Work`), el sondeo de Git (`Poll`), la vigilancia de contenedores (`WatchContainers`) y dos servidores HTTP: la interfaz en 8080 y los webhooks en 8081, separados para poder publicar solo los segundos.

**Estado (`store`).** Todo `model.State` (repos, stacks, despliegues) vive en memoria; PostgreSQL es la copia persistente. Se lee con `Snapshot()`, que devuelve una copia, y se cambia solo dentro de `Update(func(*model.State) error)`, que guarda las diferencias en una transacción y publica el evento `state`. La función de `Update` puede ejecutarse dos veces (reintento si `meta.revision` no coincide), así que no debe tener efectos externos. Un campo persistente nuevo requiere una migración y tocar `load` y `save` en `postgres.go`. Los usuarios y sesiones van aparte: `auth` consulta la base de datos directamente.

**Migraciones.** `internal/store/migrations/*.sql` se aplican por orden de nombre y la versión es su posición en la lista. Añade ficheros al final; no edites los publicados.

**Despliegue (`deploy`).** Botón, webhooks y sondeo acaban en `State.Enqueue`: hay como mucho un despliegue en cola por stack (el nuevo sustituye al anterior y hereda su tag) y se ejecutan de uno en uno. `Engine.deploy` descarga el commit, lo extrae en `<datos>/stacks/<nombre>`, escribe un override de Compose, ejecuta `pull` y `up`, espera a que los contenedores estén sanos y guarda sus imágenes fijadas, que son las que usa la vuelta atrás.
- El sondeo decide qué redesplegar comparando el hash del árbol Git de la carpeta del stack (`HeadTree`), no el commit.
- El override añade la etiqueta `muelle.config` con el hash de los ficheros montados, porque Compose no recrea el contenedor si solo cambia su contenido.
- Los servicios con la etiqueta `muelle.rolling` pasan antes por `roll` (`rolling.go`), que usa `--dry-run` para saber qué recrearía Compose. Después se ejecuta el `up` normal.
- `Preview` trabaja en `<datos>/check` y no debe tocar los contenedores.

**Programas externos.** `git` y `docker` llaman a los ejecutables, no a bibliotecas. Su entorno es la lista cerrada de `command.Env`, para que las variables de Muelle no entren en la interpolación de Compose. La salida de `Compose.Config` contiene secretos: no la registres.

**HTTP (`server`).** Las rutas están en `Server.UI`, cada una con su rol mínimo mediante `handle`. Los handlers devuelven `(any, error)`. Solo los `model.Error` (`model.Invalid`, `model.ErrNotFound`…) llegan al usuario con su mensaje; cualquier otro error se registra y se responde como 500 genérico.

**Tiempo real.** `events.Hub` y `/api/events` (SSE) avisan solo de qué ha cambiado (`state`, `containers:<stack>`, `log:<id>`), nunca del contenido: la web lo pide a la API, que comprueba permisos. Sin conexión, sondea.

**Interfaz.** `internal/server/static/app.js` es JavaScript sin framework ni compilación. Crea el DOM con `h()`, nunca con `innerHTML`, porque nombres, commits y logs son texto ajeno. La CSP solo admite recursos propios y no permite scripts ni estilos en línea.

## Pruebas

`testkit.New` da un motor completo con un repositorio Git local y los stacks indicados (`muelletest-web` usa la carpeta `web`). `testkit.FakeDocker` pone en el `PATH` un `docker` falso hecho con un script, para provocar fallos sin Docker. Un paquete nuevo que use `testkit.DB` necesita un `TestMain` que llame a `testkit.Main`.

## Restricciones

- La imagen base `docker:29-cli` está probada con el Docker antiguo de Container Manager (20.10 y 24): no subas de versión mayor sin comprobarlo.
- `MUELLE_DATA_DIR` debe tener la misma ruta dentro y fuera del contenedor, o los volúmenes relativos apuntarían a otra carpeta del NAS.
