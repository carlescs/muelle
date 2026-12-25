package model

// Kind clasifica los errores que se muestran al usuario. El servidor HTTP lo traduce a
// un código de estado.
type Kind int

const (
	KindInvalid Kind = iota + 1
	KindNotFound
	KindUnauthorized
	KindForbidden
	KindTooManyRequests
	KindUnavailable
)

// Error lleva un mensaje pensado para el usuario.
type Error struct {
	Kind    Kind
	Message string
}

func (e Error) Error() string { return e.Message }

// Invalid indica que la petición no se puede atender tal como está.
func Invalid(msg string) error { return Error{KindInvalid, msg} }

var ErrNotFound error = Error{KindNotFound, "No existe"}
