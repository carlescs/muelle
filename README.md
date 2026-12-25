# Muelle

Despliega stacks de Docker Compose desde Git en un NAS Synology. Dos contenedores: Muelle y su PostgreSQL.

- **Un repositorio, muchos stacks.** Solo se redespliega el stack cuya carpeta cambia.
- **Tres disparadores:** el botón de la web, un cambio en Git (sondeo o webhook) y una llamada desde CI, con o sin tag.
- **Vuelta atrás real.** Cada despliegue guarda el digest exacto de sus imágenes, así que funciona aunque uses `:latest`.
- **Comprueba el resultado.** Un despliegue solo es correcto si los contenedores arrancan, superan su healthcheck y no se reinician.
- **Usuarios y roles.** Cada despliegue manual guarda quién lo lanzó.
- **Simulación.** Enseña qué contenedores se crearían o recrearían, sin tocarlos.

## Instalar en el NAS

Necesitas Container Manager (DSM 7.2) y la red `traefik-net`. Copia `compose.yaml` y `.env.example` a `/volume1/docker/muelle/app` y, por SSH:

```bash
sudo mkdir -p /volume1/docker/muelle/data /volume1/docker/muelle/db
```

```bash
cd /volume1/docker/muelle/app && cp .env.example .env && chmod 600 .env
```

Pon en `.env` una `MUELLE_DB_PASSWORD` y una `MUELLE_PASSWORD` de al menos 12 caracteres (la contraseña inicial), e inicia sesión en ghcr.io. Mientras el paquete sea privado, hace falta un token *classic* de GitHub con permiso `read:packages`, que se usa como contraseña:

```bash
sudo docker login ghcr.io -u carlescs
```

```bash
sudo docker compose up -d
```

La web queda en `http://<ip-del-nas>:8085`. La primera vez se abre un asistente que:

1. pide la contraseña inicial y crea tu usuario administrador,
2. conecta tu repositorio Git,
3. te deja elegir los stacks, sin desplegar nada.

Los pasos 2 y 3 se pueden dejar para más tarde. Si no pones `MUELLE_PASSWORD`, Muelle genera una contraseña inicial en cada arranque mientras no haya usuarios:

```bash
sudo docker logs muelle
```

## Usuarios

| Rol | Puede |
| --- | --- |
| Lector | Ver el estado y el historial |
| Operador | Además, desplegar, volver atrás, simular y leer los registros de despliegue y los logs de los contenedores |
| Administrador | Además, gestionar stacks, variables, secretos, repositorios y usuarios |

Cada uno cambia su contraseña en su cuenta. Si pierdes la de un administrador, esto genera una nueva (cambia `admin` por su nombre de usuario):

```bash
sudo docker exec muelle muelle reset-password admin
```

## Base de datos

Muelle lleva su propio PostgreSQL en vez de usar uno compartido: así sigue en pie aunque despliegues o rompas el stack de ese otro. Si aun así prefieres otro servidor, quita el servicio `db` y cambia las variables `PG*`, o define `MUELLE_DATABASE_URL`.

Para hacer una copia de seguridad:

```bash
sudo docker exec muelle-db pg_dump -U muelle muelle > muelle.sql
```

Los registros de cada despliegue y las copias de Git están en `data/`. Si vienes de la primera versión, `data/state.json` se importa al arrancar.

## Adoptar stacks que ya funcionan

1. En **Repositorios**, añade el repositorio. Si es privado, usa un token *fine-grained* de GitHub con permiso *Contents: read-only*.
2. Pulsa **Elegir stacks**. El nombre debe ser el del proyecto que ya existe en el NAS (`docker compose ls -a`). Los que coinciden salen como «ya funciona en el NAS».
3. Si el `.env` del NAS no es igual que el de Git, copia las diferencias en **Variables de entorno**. Muelle usa el `.env` de Git más lo que pongas ahí, no el fichero que tengas en otra carpeta del NAS.
4. Pulsa **Simular**, revisa el resultado y despliega.
5. Activa **Desplegar al cambiar en Git** cuando estés conforme.

Empieza por un stack sin datos importantes. Si otra herramienta (Dockhand, Container Manager) despliega el mismo stack, desactívalo allí.

### Ficheros de configuración montados

Las rutas relativas (`./prometheus.yml`) salen de la copia que Muelle mantiene desde Git. Si el compose usa una ruta absoluta con variable, como `${STACK_PATH}/prometheus.yml`, añade esto a las variables del stack:

```
STACK_PATH=${MUELLE_STACK_DIR}
```

Hazlo solo si bajo esa ruta no hay también datos. Cuando cambia un fichero montado, se recrean los servicios que lo usan.

### Imágenes privadas

```bash
sudo docker exec -it -e HOME=/volume1/docker/muelle/data/home muelle docker login ghcr.io
```

## Webhooks

Van en un puerto aparte (8081) que no incluye la web. Para publicarlos con Traefik, pon en `.env` `MUELLE_PUBLIC_HOOKS=true` y `MUELLE_HOOKS_HOST=muelle-hooks.tudominio`. Sin webhooks, Git se sondea cada 2 minutos y no hace falta abrir nada.

Desde GitHub Actions, después de publicar la imagen (el secreto está en la página del stack):

```yaml
- run: |
    curl -fsS -X POST https://muelle-hooks.tudominio/hooks/stack/lydius \
      -H "Authorization: Bearer ${{ secrets.MUELLE_TOKEN }}" \
      -d '{"tag":"${{ github.ref_name }}"}'
```

El tag llega al compose en la variable que elijas en el stack (`LYDIUS_VERSION`, por ejemplo) y se conserva en los despliegues siguientes. La respuesta trae un `id`; `GET /hooks/stack/<nombre>/deployments/<id>` con el mismo token devuelve el estado.

## Seguridad

- Muelle usa el socket de Docker: quien entre en la web, o pueda escribir en un repositorio con despliegue automático, controla el NAS. No publiques el puerto 8085 en internet.
- El token de Git, las variables y los secretos se guardan sin cifrar en la base de datos. Protege sus copias de seguridad. Las contraseñas de los usuarios se guardan con Argon2id.
- La interfaz rechaza las conexiones de otros contenedores de sus redes. Si la sirves desde un proxy en un contenedor, pon `MUELLE_BLOCK_CONTAINERS=false`.
- Con token, Git no sigue redirecciones, para no entregarlo a otro servidor. Usa la URL definitiva del repositorio (en GitLab, acabada en `.git`).
- Los compose no pueden usar `provider` ni `include` remotos (`oci://` o Git): ejecutarían o traerían código ajeno al repositorio, incluso al simular.

### HTTPS

Con `http://<ip-del-nas>:8085` la contraseña viaja sin cifrar y, como los navegadores no separan las cookies por puerto, las demás webs de esa misma IP reciben la cookie de sesión. Para evitarlo, usa un nombre propio con HTTPS en el proxy inverso de DSM (*Portal de inicio de sesión › Avanzado › Proxy inverso*):

1. Origen `https://muelle.tudominio`, destino `http://localhost:8085`.
2. En *Encabezado personalizado*, añade `X-Forwarded-Proto` con el valor `https`.
3. Pon `MUELLE_BIND=127.0.0.1` en `.env`, para que el puerto 8085 deje de estar abierto en la red.

Que ese nombre solo se resuelva o se admita desde tu red local.

## Límites

- Los despliegues van de uno en uno y no se pueden cancelar (máximo 30 minutos).
- La vuelta atrás recupera compose e imágenes, no los datos: una migración de base de datos no se deshace. Usa las variables de Muelle actuales, no las de entonces.
- Si un despliegue falla no se vuelve atrás solo.
- Muelle no se despliega a sí mismo. Para actualizarlo: `sudo docker compose pull && sudo docker compose up -d`.

## Configuración

| Variable | Por defecto | |
| --- | --- | --- |
| `MUELLE_PASSWORD` | | Contraseña inicial que pide el asistente. Vacía: se genera y se escribe en el registro |
| `PGHOST`, `PGUSER`, `PGPASSWORD`, `PGDATABASE` | | Conexión con PostgreSQL. `MUELLE_DATABASE_URL` tiene prioridad |
| `MUELLE_DATA_DIR` | `/volume1/docker/muelle` | El `compose.yaml` pone `/volume1/docker/muelle/data`. Debe montarse con la misma ruta dentro y fuera |
| `MUELLE_BLOCK_CONTAINERS` | `false` | El `compose.yaml` pone `true`. Rechaza en la interfaz las conexiones de otros contenedores |
| `MUELLE_POLL_INTERVAL` | `2m` | Mínimo `10s` |

## Versiones

Cada push a `main` publica `ghcr.io/carlescs/muelle:latest` y `:sha-<commit>`, para amd64 y arm64, si pasan las pruebas. Un tag `v1.2.3` publica además `:1.2.3` y `:1.2`. Elige cuál usar con `MUELLE_VERSION` en `.env`.

## Estructura

```
cmd/muelle/        arranque, configuración y órdenes de consola
internal/
  model/           tipos y reglas sin dependencias externas
  store/           PostgreSQL y migraciones (migrations/*.sql)
  auth/            usuarios, contraseñas y sesiones
  git/, docker/    clientes de los programas git y docker
  command/         entorno con el que se ejecutan
  deploy/          cola, despliegue, vuelta atrás y vigilancia de Git
  server/          rutas HTTP, webhooks e interfaz (static/)
  testkit/         utilidades comunes de las pruebas
```

Las dependencias van en un solo sentido: `server` → `deploy` → `store`, `git`, `docker` → `model`. Para cambiar la base de datos, añade otro fichero `.sql`; no edites los ya publicados.

## Desarrollo

Para construir la imagen en local: `docker build -t ghcr.io/carlescs/muelle:latest .`

```bash
go test ./...
```

Las pruebas necesitan Docker: arrancan un PostgreSQL temporal. Para usar otro, define `MUELLE_TEST_DATABASE_URL`. Con `-short` se omiten los despliegues reales.
