#!/bin/sh
# Como imagen.sh, pero sin las llamadas que no existen en el núcleo de muchos NAS.
dir=$(dirname "$0")
DOCKER_ARGS="--security-opt seccomp=$dir/nucleo-antiguo.json" exec "$dir/imagen.sh" "$@"
