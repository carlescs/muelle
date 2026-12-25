# Muelle

Despliega stacks de Docker Compose desde Git en un NAS Synology. Un contenedor, sin base de datos y sin dependencias de Go externas.

- **Un repositorio, muchos stacks.** Solo se redespliega el stack cuya carpeta cambia.
- **Tres disparadores:** el botón de la web, un cambio en Git (sondeo o webhook) y una llamada desde CI, con o sin tag.
- **Vuelta atrás real.** Cada despliegue guarda el digest exacto de sus imágenes, así que funciona aunque uses `:latest`.
- **Comprueba el resultado.** Un despliegue solo es correcto si los contenedores arrancan, superan su healthcheck y no se reinician.
- **Simulación.** Enseña qué contenedores se crearían o recrearían, sin tocarlos.

## Instalar en el NAS

Necesitas Container Manager (DSM 7.2) y la red `traefik-net`. Copia `compose.yaml` y `.env.example` a `/volume1/docker/muelle/app` y, por SSH:

```bash
sudo mkdir -p /volume1/docker/muelle/data
```

```bash
cd /volume1/docker/muelle/app && cp .env.example .env && chmod 600 .env
```

Pon en `.env` una `MUELLE_PASSWORD` de al menos 12 caracteres e inicia sesión en ghcr.io. Mientras el paquete sea privado, hace falta un token *classic* de GitHub con permiso `read:packages`, que se usa como contraseña:

```bash
sudo docker login ghcr.io -u carlescs
```

```bash
sudo docker compose up -d
```

La web queda en `http://<ip-del-nas>:8085`.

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
- El token de Git, las variables y los secretos se guardan sin cifrar en `data/state.json`, legible solo por root. Protege también sus copias de seguridad.

## Límites

- Los despliegues van de uno en uno y no se pueden cancelar (máximo 30 minutos).
- La vuelta atrás recupera compose e imágenes, no los datos: una migración de base de datos no se deshace. Usa las variables de Muelle actuales, no las de entonces.
- Si un despliegue falla no se vuelve atrás solo.
- Muelle no se despliega a sí mismo. Para actualizarlo: `sudo docker compose pull && sudo docker compose up -d`.

## Configuración

| Variable | Por defecto | |
| --- | --- | --- |
| `MUELLE_PASSWORD` | | Obligatoria |
| `MUELLE_DATA_DIR` | `/volume1/docker/muelle` | El `compose.yaml` pone `/volume1/docker/muelle/data`. Debe montarse con la misma ruta dentro y fuera |
| `MUELLE_POLL_INTERVAL` | `2m` | Mínimo `10s` |

## Versiones

Cada push a `main` publica `ghcr.io/carlescs/muelle:latest` y `:sha-<commit>`, para amd64 y arm64, si pasan las pruebas. Un tag `v1.2.3` publica además `:1.2.3` y `:1.2`. Elige cuál usar con `MUELLE_VERSION` en `.env`.

## Desarrollo

Para construir la imagen en local: `docker build -t ghcr.io/carlescs/muelle:latest .`

```bash
go test ./...
```

Con Docker en marcha también se ejecutan las pruebas de integración; `-short` las omite.
