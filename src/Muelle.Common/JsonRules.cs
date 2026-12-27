using System.Collections;
using System.Text.Json.Serialization.Metadata;

namespace Muelle.Common;

/// <summary>Reglas de JSON que los atributos de System.Text.Json no saben expresar.</summary>
public static class JsonRules
{
    /// <summary>Omite las propiedades indicadas de T cuando están vacías: "", 0 o una lista sin elementos.</summary>
    public static Action<JsonTypeInfo> OmitEmpty<T>(params string[] names) => info =>
    {
        if (info.Type != typeof(T)) return;
        foreach (var p in info.Properties)
        {
            if (names.Contains(p.Name)) p.ShouldSerialize = (_, v) => v is not (null or "" or 0 or ICollection { Count: 0 });
        }
    };
}
