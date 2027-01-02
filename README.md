# Muelle

Despliega stacks de Docker Compose desde Git en un NAS Synology. Dos contenedores: Muelle y su PostgreSQL.

- **Un repositorio, muchos stacks.** Solo se redespliega el stack cuya carpeta cambia.
- **Tres disparadores:** el botón de la web, un cambio en Git (sondeo o webhook) y una llamada desde CI, con o sin tag.
- **Vuelta atrás real.** Cada despliegue guarda el digest exacto de sus imágenes, así que funciona aunque uses `:latest`.
- **Vuelve sola, si lo pides.** Si una versión nueva no arranca, Muelle [recupera la anterior](#volver-atrás-si-falla).
- **Comprueba el resultado.** Un despliegue solo es correcto si los contenedores arrancan, superan su healthcheck y no se reinician.
- **Sin corte, si lo pides.** El contenedor antiguo sigue sirviendo hasta que el nuevo [supera su healthcheck](#actualizar-sin-corte).
- **Usuarios y roles.** Cada despliegue manual guarda quién lo lanzó.
- **En tiempo real.** El estado, los contenedores y el registro se actualizan solos en cuanto cambian.
- **Avisos en el móvil.** Te [avisa](#avisos) si falla un despliegue o se cae un contenedor.
- **Imágenes nuevas.** Avisa de las [actualizaciones](#actualizaciones-de-imágenes) y enseña sus notas de versión. En GitHub, [crea el pull request](#crear-el-pull-request) que cambia el tag.
- **Cambios a mano.** Dice qué contenedores ya [no están como los desplegó](#cambios-hechos-fuera-de-muelle), y al desplegar los corrige.
- **Se actualiza solo.** Un botón [cambia Muelle por su versión nueva](#actualizar-muelle) y vuelve a la anterior si no funciona.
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

La web escucha en el puerto 8085 y se usa a través de un proxy con [HTTPS](#https). La primera vez se abre un asistente que:

1. pide la contraseña inicial y crea tu usuario administrador,
2. conecta tu repositorio Git,
3. te deja elegir los stacks, sin desplegar nada.

Los pasos 2 y 3 se pueden dejar para más tarde. Si no pones `MUELLE_PASSWORD`, Muelle genera una contraseña inicial en cada arranque mientras no haya usuarios:

```bash
sudo docker logs muelle
```

## Actualizar Muelle

Cada 6 horas Muelle busca una imagen nueva de sí mismo. Un administrador la instala en **Ajustes › Muelle** con **Actualizar**; nunca lo hace solo. Muelle:

1. espera a que termine el despliegue en curso y deja los demás en cola,
2. descarga la imagen y copia sus tablas dentro de la misma base de datos,
3. arranca un contenedor auxiliar, `muelle-relevo`, que sustituye el de Muelle con tu `compose.yaml` y desaparece al terminar.

La web y los webhooks dejan de responder unos segundos; tus stacks siguen en marcha y la base de datos no se reinicia. Si la versión nueva no supera su healthcheck en 3 minutos, el auxiliar vuelve a la anterior, y esta recupera las tablas si la nueva las había cambiado. En ese caso se pierde lo que se guardara en Muelle durante la actualización. Un webhook que llegue durante el corte se pierde: los cambios de Git los recoge el sondeo, pero un tag enviado por CI hay que repetirlo.

- **Con el tag `latest`**, el que trae `compose.yaml`, o uno como `1.4`. Si fijas una versión exacta en `MUELLE_VERSION`, Muelle avisa de la nueva, pero tienes que cambiarla tú y aplicarla a mano.
- **El compose tiene que estar como cuando se creó el contenedor.** Si has cambiado la imagen, las variables, las carpetas o los puertos, falla sin tocar nada y dice qué ha cambiado: aplícalo antes a mano.
- **Si la imagen es privada**, inicia sesión en [**Ajustes › Imágenes**](#imágenes-privadas): Muelle no usa la sesión que abriste por SSH.
- **No cambia PostgreSQL**, solo Muelle.
- La copia de las tablas solo sirve para volver atrás en ese momento y se borra al terminar. No sustituye a [tu copia de seguridad](#base-de-datos).

Para hacerlo a mano, o si no se puede de la otra forma:

```bash
cd /volume1/docker/muelle/app && sudo docker compose pull && sudo docker compose up -d
```

## Usuarios

| Rol | Puede |
| --- | --- |
| Lector | Ver el estado y el historial |
| Operador | Además, desplegar, volver atrás, simular y leer los registros de despliegue y los logs de los contenedores |
| Administrador | Además, gestionar stacks, variables, secretos, repositorios, usuarios, avisos y telemetría, y actualizar Muelle |

Cada uno cambia su contraseña en su cuenta. Si pierdes la de un administrador, esto genera una nueva y retira sus llaves de acceso (cambia `admin` por su nombre de usuario):

```bash
sudo docker exec muelle muelle reset-password admin
```

### Llaves de acceso

En su cuenta, cada usuario puede añadir llaves de acceso (*passkeys*) para entrar con la huella, la cara o el PIN del dispositivo, o con una llave de seguridad, en vez de la contraseña. La contraseña sigue sirviendo.

- Hacen falta [HTTPS](#https) y un nombre de dominio: no funcionan con una dirección IP.
- Cada llave solo vale en el dominio donde se creó. Si cambias el de Muelle, entra con la contraseña y créalas de nuevo.
- Si un administrador cambia la contraseña de otro usuario, también se eliminan las llaves de este. Si la cambias tú en tu cuenta, las tuyas se conservan.

## Base de datos

Muelle lleva su propio PostgreSQL en vez de usar uno compartido: así sigue en pie aunque despliegues o rompas el stack de ese otro. Si aun así prefieres otro servidor, quita el servicio `db` y cambia las variables `PG*`, o define `MUELLE_DATABASE_URL`.

Para hacer una copia de seguridad:

```bash
sudo docker exec muelle-db pg_dump -U muelle muelle > muelle.sql
```

Guarda también, en otro sitio, `data/clave-secretos`: sin ese fichero no se pueden leer los [secretos cifrados](#secretos-cifrados) de la copia.

Los registros de cada despliegue y las copias de Git están en `data/`. Si vienes de la primera versión, `data/state.json` se importa al arrancar.

### Secretos cifrados

La base de datos guarda cifrados (AES-256-GCM) los tokens de Git, las variables de los stacks, los secretos de los webhooks, la dirección de los avisos y las cabeceras de los avisos y de la telemetría. La clave, `data/clave-secretos`, se crea sola la primera vez que arranca Muelle, que cifra entonces lo que ya hubiera. No hay que configurar nada.

- **De qué protege.** De quien consiga una copia de la base de datos, o acceso solo a ella. No de quien entre en el NAS o lea la carpeta `data/`: ahí está la clave, y los `.env` de los stacks tienen que estar sin cifrar para que Compose los lea.
- **Las copias antiguas siguen sin cifrar.** Bórralas o cambia los tokens que contengan.
- **No se puede volver a una versión anterior de Muelle** sin restaurar una copia de antes de actualizar, salvo cuando Muelle [vuelve solo](#actualizar-muelle) porque la nueva no funciona. Haz una.

Si la clave falta o no es la de esa base de datos, Muelle no arranca. Recupera el fichero de una copia. Si se ha perdido, esto borra los secretos, y solo eso:

```bash
sudo docker compose run --rm muelle forget-secrets
```

Después, reinicia Muelle y escribe otra vez los tokens, las variables y los avisos. Los webhooks tienen secretos nuevos. El despliegue automático queda desactivado en todos los stacks, para que ninguno se despliegue sin sus variables.

## Adoptar stacks que ya funcionan

1. En **Ajustes › Repositorios**, añade el repositorio. Si es privado, usa un token *fine-grained* de GitHub con permiso *Contents: read-only*; para [crear pull requests](#crear-el-pull-request) necesita más.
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

### Actualizar sin corte

Por defecto, Compose detiene el contenedor antiguo antes de arrancar el nuevo. Para que el antiguo siga en marcha hasta que el nuevo responda, marca el servicio en **Actualizar sin corte**, en la configuración del stack. Salen los servicios que ya tienen contenedores, y se aplica desde el siguiente despliegue.

Si prefieres guardarlo en Git, añade una etiqueta al servicio. Tiene prioridad sobre lo que marques en la web: con `"true"` se actualiza siempre sin corte y con `"false"`, nunca.

```yaml
services:
  web:
    image: ghcr.io/ejemplo/web:${IMAGE_TAG}
    labels:
      muelle.rolling: "true"
    healthcheck:
      test: ["CMD", "wget", "-qO-", "http://127.0.0.1:8080/health"]
      interval: 5s
```

Muelle arranca el contenedor nuevo junto al antiguo, espera a que supere su healthcheck y siga así 5 segundos, y entonces detiene el antiguo. Si no lo supera en 3 minutos, retira el nuevo, copia sus logs en el registro y el despliegue falla con el antiguo en marcha. Lo que no cambia no se toca, y la vuelta atrás funciona igual; si el compose al que se vuelve no admite dos copias de un servicio marcado en la web, ese se actualiza con corte.

El servicio necesita:

- **Un healthcheck**, en el compose o en la imagen. Es lo que indica que ya responde.
- **Un proxy delante**, como Traefik, que reparta entre los dos contenedores. No puede tener `container_name` ni publicar un puerto fijo, porque ambos chocarían; Muelle lo rechaza antes de tocar nada.
- **Admitir dos copias a la vez** sobre los mismos volúmenes y la misma base de datos. No lo uses con PostgreSQL ni con nada que bloquee sus ficheros.

Ten en cuenta que:

- El número final del nombre cambia (`web-1` pasa a ser `web-2`). Entre contenedores, usa el nombre del servicio.
- Los volúmenes anónimos no pasan al contenedor nuevo y los hooks `pre_stop` no se ejecutan.
- Si cambias las etiquetas de un router de Traefik, los dos contenedores lo definen distinto mientras conviven y Traefik descarta ese router: en ese despliegue sí hay corte.
- Al detener el antiguo, Traefik puede enviarle alguna petición hasta que se entera. Para no perder ninguna, pon al router un middleware `retry` y arranca Traefik con `--serverstransport.forwardingtimeouts.dialtimeout=500ms`: sin lo segundo, esa petición espera hasta 30 segundos.
- Los servicios de un solo uso de los que depende, como una migración, pueden ejecutarse más de una vez en el mismo despliegue.

### Volver atrás si falla

Con **Volver atrás si falla**, en la configuración de cada stack, un despliegue que deja los contenedores sin funcionar se deshace solo: Muelle vuelve al último correcto, con su compose y sus imágenes exactas. Está desactivado mientras no lo marques.

- **No recupera los datos.** Si la versión nueva migra la base de datos y después falla, la anterior puede no funcionar con ella. No lo actives en esos stacks.
- **Solo si hace falta.** Si el despliegue falla antes de tocar los contenedores, por ejemplo al descargar o construir una imagen, la versión anterior sigue en marcha y no hay nada que deshacer.
- **Una sola vez.** Si la vuelta atrás también falla, no se repite. Tampoco se lanza si ya espera otro despliegue del stack entero, que es más nuevo.
- **Solo lo que cambiaba.** Si falla la [actualización de un servicio](#actualizaciones-de-imágenes), los demás siguen como están.
- La vuelta atrás pasa delante de los demás stacks en cola y aparece en el historial como «Vuelta atrás automática». Lo que ha fallado sigue sin desplegar hasta el siguiente cambio en Git.
- No actúa si Muelle se reinicia a mitad de un despliegue, ni si el servicio falla después de darse por bueno.

### Cambios hechos fuera de Muelle

Al terminar bien un despliegue, Muelle anota cómo queda cada servicio. Si después alguien lo cambia por SSH, con Container Manager o con otra herramienta, la lista de stacks dice «cambiado fuera de Muelle» y la página del stack, qué servicio y por qué:

- usa otra imagen o tiene otra configuración: variables, comando, puertos, volúmenes, redes, límites o política de reinicio;
- está parado, si su `restart` es `always` o `unless-stopped`. Con otra política no se sabe si ha terminado su trabajo;
- ya no tiene contenedor, tiene más o menos de los que se desplegaron, o no estaba en el despliegue.

**Desplegar** lo corrige, también los cambios que Compose no nota. Muelle no corrige nada solo ni envía avisos por esto. Reiniciar un contenedor o recrearlo igual no cuenta como cambio.

No se detecta lo que se cambia dentro de un contenedor (`docker exec`) ni en los ficheros del NAS. En los stacks desplegados con una versión anterior de Muelle, empieza a funcionar tras el siguiente despliegue; y si el último falló, no se compara nada.

### Imágenes privadas

Para usar imágenes privadas de ghcr.io, un administrador inicia sesión en **Ajustes › Imágenes** con su usuario de GitHub y un token *classic* con permiso `read:packages` (ghcr.io no admite los *fine-grained*). Muelle comprueba las credenciales antes de guardarlas y las usa para desplegar y para buscar actualizaciones.

Para otros registros, por SSH:

```bash
sudo docker exec -it -e HOME=/volume1/docker/muelle/data/home muelle docker login registro.ejemplo.com
```

## Actualizaciones de imágenes

Cada 6 horas, y cuando un stack cambia de imágenes, Muelle pregunta a los registros si hay algo nuevo. No descarga ni despliega nada: lo enseña en la lista de stacks, con el servicio y la versión nueva, en la página de cada stack y, juntas, en [**Actualizaciones**](#actualizar-varios-stacks). En las dos últimas también se puede comprobar al momento. Distingue dos casos:

- **El mismo tag apunta a otra imagen** (`:latest`, `:18-alpine`): se instala con un botón, servicio a servicio (**Actualizar**) o en el stack entero (**Actualizar todo**, que es un despliegue normal).
- **Hay un tag con una versión más alta** (`v3.1.2` → `v3.2.0`): hay que cambiarlo en Git, a mano o con [**Crear PR**](#crear-el-pull-request). Solo se comparan tags con la misma forma, así que `18-alpine` avisa de `19-alpine`, pero no de `19` ni de `19.1-alpine`.

Al actualizar un servicio, los demás siguen como están y se usa el compose del último despliegue correcto, no los cambios de Git pendientes. Si otro servicio usa su red, su IPC o sus procesos (`network_mode: service:vpn`), o depende de él con `restart: true`, se recrea o reinicia con él. Varias actualizaciones seguidas del mismo stack se juntan en una. Queda en el historial como cualquier despliegue, con su vuelta atrás. Si el último despliegue del stack entero falló, primero hay que repetirlo.

No se comprueban las imágenes construidas en el NAS ni las que quedan fijadas por su digest tras una vuelta atrás.

### Actualizar varios stacks

**Actualizaciones** reúne las imágenes nuevas de todos los stacks. **Buscar actualizaciones** los comprueba uno a uno. Marca las imágenes que quieras, el stack entero o todas, y pulsa **Actualizar**: cada stack se actualiza en un solo despliegue, de uno en uno, y tiene su pestaña con el estado y el registro. Las pestañas siguen ahí al cambiar de página, pero no al recargarla; los registros quedan en la página de cada stack.

Las imágenes que necesitan un cambio en Git, porque hay un tag más nuevo o el compose fija el digest, salen en la lista pero no se pueden marcar. Con el filtro de arriba se ven solo las **Directas**, que se instalan con un botón, o solo las que **Necesitan PR**. Una imagen puede ser de las dos.

### Novedades

**Novedades** enseña las notas de las versiones que hay entre la tuya y la nueva. Salen de las *releases* de GitHub del repositorio que indica la imagen (`org.opencontainers.image.source`). Si no lo indica, como las oficiales de Docker Hub, o indica otro, ponlo en el servicio:

```yaml
    labels:
      muelle.source: https://github.com/redis/redis
```

Si no se sabe qué versión está en marcha, se enseñan las cinco últimas. GitHub admite 60 consultas por hora sin identificarse; para tener más, o para leer repositorios privados, pon en `.env` un token en `MUELLE_GITHUB_TOKEN`.

### Crear el pull request

Si el repositorio está en GitHub y tiene token, **Crear PR** propone el cambio de tag por ti. Al fusionarlo, el stack se despliega como con cualquier otro cambio en Git. Muelle nunca escribe en la rama que despliega: crea otra, `muelle/<stack>/<imagen>-<tag>`.

- **Permisos.** El token *fine-grained* necesita *Contents* y *Pull requests* de lectura y escritura, solo en ese repositorio. Cámbialo en **Ajustes › Repositorios**.
- **Qué cambia.** El fichero compose del stack, en todos los servicios que usan esa misma imagen. Si el compose fija el digest, pone el de la versión nueva.
- **Versiones en el `.env`.** Si el tag sale de una variable (`image: app:${VERSION}`) que está en el `.env` del repositorio, junto al compose, cambia ahí su valor. Si otras imágenes usan la misma variable también cambian de versión: el PR dice cuáles.
- **Qué no puede cambiar.** Un tag que sale de otro fichero (`include`, `extends`), del valor por defecto de una variable (`${VERSION:-1.0}`), de las variables de entorno del stack en Muelle, que no están en Git, o del tag que envía CI. Muelle lo dice y no crea nada.
- Si el PR ya está abierto, enseña ese en vez de crear otro. Los de versiones anteriores que sigan abiertos los cierras tú.

## Avisos

Muelle puede avisarte de lo que pasa cuando no miras la web. Un administrador lo activa en **Ajustes › Avisos**, donde se elige de qué avisar:

| Aviso | Cuándo | `event` |
| --- | --- | --- |
| Despliegues | Uno falla o se interrumpe | `deployment.failed` |
| | El primero correcto después de un fallo | `deployment.recovered` |
| | Muelle ha [vuelto solo](#volver-atrás-si-falla) a la versión anterior | `deployment.rolled_back` |
| Contenedores | Uno lleva 2 minutos parado con error, reiniciándose o sin superar su healthcheck | `container.down` |
| | Lleva 2 minutos funcionando de nuevo | `container.recovered` |
| Imágenes nuevas | Hay una [actualización](#actualizaciones-de-imágenes) de la que aún no se ha avisado | `updates.available` |

- **Con [ntfy](https://ntfy.sh)**, instala su aplicación en el móvil, suscríbete a un tema y pon su dirección, como `https://ntfy.sh/mi-tema`. En el servidor público, quien conozca el nombre del tema puede leer los avisos, que incluyen nombres de stacks, errores y mensajes de commit: elige uno difícil de adivinar o usa tu propio servidor.
- **Con un webhook**, Muelle hace un `POST` con `{"event", "stack", "title", "message", "time"}`. `stack` está vacío si el aviso es de varios. Sirve para n8n, Home Assistant o un programa tuyo; Slack y Discord esperan otro formato.
- **Cabeceras**, si el servidor pide credenciales: `Authorization: Bearer tk_…`.

Al guardar se envía un aviso de prueba, con `event` igual a `test`. Si el servidor no responde, los avisos se reintentan cada minuto, hasta 50 pendientes; los que queden al reiniciar Muelle se pierden.

Un contenedor que termina con código 0 se considera correcto y no avisa. Si lo detienes a mano y termina con otro código, sí. Los que rompe un despliegue fallido no dan un segundo aviso.

## Telemetría

Muelle puede enviar sus trazas, sus métricas y su registro a un [colector de OpenTelemetry](https://opentelemetry.io/docs/collector/). Está desactivado: un administrador lo activa en **Ajustes › Telemetría** con la dirección del colector, y se aplica sin reiniciar.

- **Dirección y protocolo:** `http://otel-collector:4317` con gRPC o `http://otel-collector:4318` con HTTP. En HTTP, Muelle añade `/v1/traces`, `/v1/metrics` y `/v1/logs`. El contenedor de Muelle debe compartir una red con el colector.
- **Cabeceras**, si el colector pide credenciales. No se vuelven a mostrar, y hay que escribirlas de nuevo si cambia la dirección.

Al guardar, Muelle prueba el colector y enseña el error si no acepta los envíos. Si más tarde deja de responder, lo indican esa página y el registro; lo que no se puede enviar se pierde, y los despliegues no se ven afectados.

| Señal | Qué contiene |
| --- | --- |
| Trazas | Cada despliegue, con sus pasos de Git y Compose, las comprobaciones de Git y de imágenes, las peticiones HTTP y las consultas a PostgreSQL, sin sus valores |
| Métricas | `muelle.deployment.duration`, por stack, origen y resultado; y las de HTTP, PostgreSQL y .NET |
| Registro | Lo mismo que `docker logs muelle`, salvo la contraseña inicial. No incluye la salida de los despliegues |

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
- Los secretos se guardan [cifrados en la base de datos](#secretos-cifrados), pero no en la carpeta `data/`: protégela. Las credenciales de los registros de imágenes no se cifran, porque las lee Docker: están en `home/.docker/config.json`, en la carpeta de datos. Las contraseñas de los usuarios se guardan con Argon2id.
- Si tu proxy no es un contenedor, `MUELLE_BLOCK_CONTAINERS=true` cierra la interfaz a los demás contenedores de sus redes. Con Traefik, déjalo en `false`.
- Un token que puede [crear pull requests](#crear-el-pull-request) también puede escribir en la rama que se despliega, y quien lo robe controlaría el NAS. Dáselo a un solo repositorio, con caducidad, y protege la rama en GitHub.
- Con token, Git no sigue redirecciones, para no entregarlo a otro servidor. Usa la URL definitiva del repositorio (en GitLab, acabada en `.git`).
- Los compose no pueden usar `provider` ni `include` remotos (`oci://` o Git): ejecutarían o traerían código ajeno al repositorio, incluso al simular.

### HTTPS

La interfaz necesita HTTPS: la cookie de sesión es `Secure` y con `http://<ip-del-nas>:8085` el navegador la descarta, así que no se puede entrar. Ponle delante un proxy, accesible solo desde tu red local:

- **Traefik**, en la red `traefik-net`: un router con TLS hacia `muelle`, puerto 8080.
- **Proxy inverso de DSM** (*Portal de inicio de sesión › Avanzado › Proxy inverso*): de `https://muelle.tudominio` a `http://localhost:8085`.

La web recibe los cambios por una conexión que se queda abierta (`/api/events`, *Server-Sent Events*). Los dos proxys la admiten sin configurar nada. Si otro la corta o la retiene, la web pregunta cada pocos segundos.

Con `MUELLE_BIND=127.0.0.1` en `.env`, el puerto 8085 deja de estar abierto en la red. No lo pongas si tu proxy entra por `<ip-del-nas>:8085`.

## Límites

- Los despliegues van de uno en uno y no se pueden cancelar (máximo 30 minutos).
- La vuelta atrás recupera compose e imágenes, no los datos: una migración de base de datos no se deshace. Usa las variables de Muelle actuales, no las de entonces.
- Si falla la descarga de las imágenes por un corte del registro, se intenta hasta tres veces. Si la imagen no existe, falta permiso o se alcanza el límite de descargas, falla a la primera.
- Un despliegue que falla no se reintenta solo: espera a otro cambio en la carpeta del stack o a que lo lances a mano. Los [avisos](#avisos) lo dicen.
- Si un despliegue falla no se vuelve atrás solo, salvo que lo [actives en el stack](#volver-atrás-si-falla). Los servicios que se [actualizan sin corte](#actualizar-sin-corte) conservan siempre la versión anterior si la nueva no responde.
- Muelle no puede ser uno de sus stacks. Se actualiza [desde Ajustes](#actualizar-muelle).

## Configuración

| Variable | Por defecto | |
| --- | --- | --- |
| `MUELLE_PASSWORD` | | Contraseña inicial que pide el asistente. Vacía: se genera y se escribe en el registro |
| `PGHOST`, `PGUSER`, `PGPASSWORD`, `PGDATABASE` | | Conexión con PostgreSQL. `MUELLE_DATABASE_URL` tiene prioridad |
| `MUELLE_DATA_DIR` | `/volume1/docker/muelle` | El `compose.yaml` pone `/volume1/docker/muelle/data`. Debe montarse con la misma ruta dentro y fuera |
| `MUELLE_BLOCK_CONTAINERS` | `false` | `true` rechaza en la interfaz las conexiones de otros contenedores |
| `MUELLE_POLL_INTERVAL` | `2m` | Mínimo `10s` |
| `MUELLE_UPDATE_INTERVAL` | `6h` | Cada cuánto se buscan imágenes nuevas. Mínimo `15m` |
| `MUELLE_GITHUB_TOKEN` | | Token de GitHub para leer las notas de versión. Opcional |

## Versiones

Cada push a `main` publica `ghcr.io/carlescs/muelle:latest` y `:sha-<commit>`, para amd64 y arm64, si pasan las pruebas. Elige cuál usar con `MUELLE_VERSION` en `.env`.

Las versiones siguen el [versionado semántico](https://semver.org/lang/es/) y salen solas de los mensajes de los commits, que usan [Conventional Commits](https://www.conventionalcommits.org/es). Cuando llegan a `main` cambios que publicar, CI publica además `:1.2.3` y `:1.2` y crea el tag `v1.2.3` y la *release* de GitHub:

| Commits desde la última versión | Versión |
| --- | --- |
| `feat!:`, `fix!:`… o un pie `BREAKING CHANGE:` | 1.2.3 → 2.0.0 |
| `feat:` | 1.2.3 → 1.3.0 |
| `fix:`, `perf:` o `revert:` | 1.2.3 → 1.2.4 |
| Solo `docs:`, `test:`, `ci:`, `build:`, `chore:`, `refactor:` o `style:` | No hay versión nueva |

La primera es la 1.0.0. En los pull requests, CI falla si algún commit no sigue el formato. Si fusionas con *squash*, el título del pull request también debe seguirlo.

## Estructura

```
src/
  Muelle/          arranque, configuración y órdenes de consola
  Muelle.Common/   registro, duraciones y ayudas para JSON
  Muelle.Model/    tipos y reglas sin dependencias externas
  Muelle.Events/   avisos de cambios para la interfaz
  Muelle.Database/ conexión con PostgreSQL
  Muelle.Store/    estado guardado y migraciones (migrations/*.sql)
  Muelle.Auth/     usuarios, contraseñas, llaves de acceso y sesiones
  Muelle.Git/, Muelle.Docker/  clientes de los programas git y docker
  Muelle.Command/  entorno con el que se ejecutan
  Muelle.Registry/ consultas a los registros de imágenes
  Muelle.Updates/  imágenes nuevas, notas de versión y actualización del propio Muelle
  Muelle.Notifications/ avisos por ntfy o webhook
  Muelle.Telemetry/ envío a un colector de OpenTelemetry
  Muelle.Deploy/   cola, despliegue, vuelta atrás y vigilancia de Git
  Muelle.Server/   rutas HTTP, webhooks e interfaz ya compilada (static/)
tests/             pruebas y sus utilidades comunes (Testkit/)
web/               fuente de la interfaz (Angular y Tailwind)
```

Las dependencias van en un solo sentido: `Server` → `Deploy` → `Store`, `Git`, `Docker` → `Model`, `Server` → `Updates` → `Store`, `Docker`, `Registry`, `Server` → `Registry`, `Server` → `Notifications` → `Updates`, `Store`, `Docker`, y `Server` → `Telemetry` → `Store`; `Events` no depende de ninguno. Para cambiar la base de datos, añade otro fichero `.sql`; no edites los ya publicados.

## Desarrollo

Muelle está escrito en C# con .NET 11 y se compila con AOT: la imagen lleva un programa nativo, sin el entorno de .NET. Para construirla en local, para la arquitectura de tu equipo: `docker build -t ghcr.io/carlescs/muelle:latest .`

```bash
dotnet test --solution Muelle.slnx
```

Las pruebas necesitan Docker: arrancan un PostgreSQL temporal. Para usar otro, define `MUELLE_TEST_DATABASE_URL`. Con `--filter-not-trait Category=Docker` se omiten los despliegues reales.

Esas pruebas no usan el programa compilado con AOT. Para comprobarlo, arranca con él la prueba que recorre Muelle entero (también acepta `tests/imagen.sh`, que usa la imagen `muelle-prueba`):

```bash
dotnet publish src/Muelle -c Release -o /tmp/muelle
MUELLE_TEST_BINARY=/tmp/muelle/muelle dotnet test --solution Muelle.slnx --filter-method Muelle.Tests.AppTests.Serves
```

En `main` y en los pull requests, CI analiza el código con [Lydius](https://github.com/carlescs/lydius) y le envía la cobertura de las pruebas. Necesita el token de CI del proyecto en el secreto `LYDIUS_TOKEN` del repositorio; sin él, se salta el análisis. En un pull request, no superar el control de calidad hace fallar el job; en `main` no impide publicar la imagen.

La interfaz está en `web/`: es una aplicación de Angular con estilos de Tailwind y necesita Node 22.22.3 o posterior, o 24.15 o posterior. Lo que genera, `src/Muelle.Server/static/`, está en el repositorio, así que para compilar Muelle basta con el SDK de .NET (con AOT, además clang). Si cambias algo de `web/`, regenéralo y súbelo también (CI lo comprueba):

```bash
cd web && npm ci --ignore-scripts && npm run build
```

`npm test` ejecuta sus pruebas y `npm run format` le da formato. Para desarrollar, `npm start` la sirve en `http://localhost:4200`, se recarga con cada cambio y envía la API a un Muelle en marcha en el puerto 8080.
