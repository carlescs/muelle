namespace Muelle.Registry;

/// <summary>Una referencia a una imagen: ghcr.io/a/b:1@sha256:x.</summary>
public sealed record ImageRef(string Host, string Name, string Tag, string Digest)
{
    /// <summary>Completa una referencia como lo hace Docker: nginx es docker.io/library/nginx:latest.</summary>
    public static ImageRef Parse(string s)
    {
        string tag = "", digest = "";
        if (s.IndexOf('@') is >= 0 and var at) (s, digest) = (s[..at], s[(at + 1)..]);
        var colon = s.LastIndexOf(':');
        if (colon > s.LastIndexOf('/')) (s, tag) = (s[..colon], s[(colon + 1)..]);
        if (tag == "" && digest == "") tag = "latest";
        var (host, name) = ("docker.io", s);
        if (s.IndexOf('/') is >= 0 and var slash && s[..slash] is var first && (first.AsSpan().ContainsAny('.', ':') || first == "localhost"))
            (host, name) = (first, s[(slash + 1)..]);
        if (host == "index.docker.io") host = "docker.io";
        if (host == "docker.io" && !name.Contains('/')) name = "library/" + name;
        return new(host, name, tag, digest);
    }
}
