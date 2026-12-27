namespace Muelle.Model;

/// <summary>
/// Clasifica los errores que se muestran al usuario. El servidor HTTP lo traduce a un código de estado.
/// </summary>
public enum ErrorKind { Invalid, NotFound, Unauthorized, Forbidden, TooManyRequests, Unavailable }

/// <summary>Un error con un mensaje pensado para el usuario.</summary>
public sealed class UserError(ErrorKind kind, string message) : Exception(message)
{
    public ErrorKind Kind => kind;

    /// <summary>La petición no se puede atender tal como está.</summary>
    public static UserError Invalid(string message) => new(ErrorKind.Invalid, message);

    public static UserError NotFound() => new(ErrorKind.NotFound, "No existe");
}
