using System.Text.Json;
using System.Text.Json.Serialization;

namespace Muelle.Auth;

/// <summary>De menos a más permisos.</summary>
[JsonConverter(typeof(RoleConverter))]
public enum Role
{
    /// <summary>Ve estado, historial y registros de despliegue.</summary>
    Viewer,
    /// <summary>Además despliega, vuelve atrás, simula y lee logs.</summary>
    Operator,
    /// <summary>Además configura stacks, repositorios, secretos y usuarios.</summary>
    Admin,
}

/// <summary>Escribe los roles en minúsculas, como en la base de datos.</summary>
public sealed class RoleConverter() : JsonStringEnumConverter<Role>(JsonNamingPolicy.CamelCase, allowIntegerValues: false);

public sealed record User(long Id, string Username, Role Role, bool Disabled, DateTime CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? LastLogin);

/// <summary>Una llave de acceso tal como la ve su dueño. Id va en base64url.</summary>
public sealed record Passkey(string Id, string Name, DateTime CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? LastUsed);
