// Package command prepara el entorno de los programas externos.
package command

import (
	"os"
	"path/filepath"
)

// Env es una lista cerrada: las variables de Muelle (TZ, contraseña...) no
// deben colarse en la interpolación de los ficheros compose.
func Env(dataDir string) []string {
	env := []string{"HOME=" + filepath.Join(dataDir, "home")}
	for _, k := range []string{"PATH", "DOCKER_HOST", "DOCKER_API_VERSION", "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "http_proxy", "https_proxy", "no_proxy", "SSL_CERT_FILE"} {
		if v, ok := os.LookupEnv(k); ok {
			env = append(env, k+"="+v)
		}
	}
	return env
}
