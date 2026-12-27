#!/bin/sh
# Ejecuta la imagen muelle-prueba como si fuera el programa: MUELLE_TEST_BINARY=$PWD/tests/imagen.sh
# DOCKER_ARGS son más opciones de docker run.
PATH=${PATH#*:} # sin el docker falso que la prueba pone delante
# shellcheck disable=SC2086 # son varias opciones
exec docker run --rm --network host --user "$(id -u):$(id -g)" -v "$MUELLE_DATA_DIR:$MUELLE_DATA_DIR" $DOCKER_ARGS \
  -e MUELLE_DATABASE_URL -e MUELLE_DATA_DIR -e MUELLE_PASSWORD -e MUELLE_BLOCK_CONTAINERS muelle-prueba "$@"
