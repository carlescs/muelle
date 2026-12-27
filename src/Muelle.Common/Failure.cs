namespace Muelle.Common;

/// <summary>
/// Un fallo previsto, con un mensaje que se entiende sin la traza: sirve para el registro de un
/// despliegue. El servidor HTTP no lo enseña; para eso está <c>UserError</c>.
/// </summary>
public class Failure(string message, Exception? inner = null) : Exception(message, inner);
