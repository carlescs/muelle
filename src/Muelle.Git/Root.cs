using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Muelle.Git;

/// <summary>
/// Abre ficheros dentro de una carpeta sin salir nunca de ella: un enlace simbólico que lleve fuera
/// es un error. Recorre la ruta con openat, tramo a tramo, para que tampoco sirva cambiar una
/// carpeta por un enlace mientras tanto. Los enlaces que se quedan dentro funcionan.
/// </summary>
internal sealed partial class Root : IDisposable
{
    private const int MaxLinks = 40;
    private readonly SafeFileHandle root;

    private Root(SafeFileHandle root) => this.root = root;

    /// <summary>Abre la carpeta. Lanza FileNotFoundException si no existe.</summary>
    public static Root Open(string dir) => new(Native.OpenAt(null, dir, Native.Directory, dir));

    public void Dispose() => root.Dispose();

    /// <summary>Indica si el fichero existe. Lanza IOException si la ruta sale de la carpeta.</summary>
    public bool Exists(string name)
    {
        try
        {
            using var f = Resolve(name, Native.PathOnly);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Lee un fichero, o devuelve null si no existe.</summary>
    public byte[]? Read(string name)
    {
        try
        {
            // Sin esperar: abrir una tubería que alguien haya dejado ahí bloquearía a Muelle.
            using var f = new FileStream(Resolve(name, Native.ReadOnly | Native.NonBlock), FileAccess.Read);
            using var copy = new MemoryStream();
            f.CopyTo(copy);
            return copy.ToArray();
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Crea o vacía un fichero, que solo podrá leer su dueño, y lo escribe.</summary>
    public void Write(string name, ReadOnlySpan<byte> content)
    {
        using var f = new FileStream(Resolve(name, Native.WriteOnly | Native.Create | Native.Truncate | Native.NonBlock), FileAccess.Write);
        f.Write(content);
    }

    /// <summary>Borra un fichero, si existe. De un enlace borra el enlace.</summary>
    public void Remove(string name)
    {
        var cut = name.LastIndexOf('/');
        try
        {
            using var parent = Resolve(cut < 0 ? "." : name[..cut], Native.Directory);
            Native.Unlink(parent, name[(cut + 1)..], name);
        }
        catch (FileNotFoundException)
        {
            // Ya no estaba.
        }
    }

    private SafeFileHandle Resolve(string name, int flags)
    {
        var dirs = new Stack<SafeFileHandle>(); // por donde se ha bajado, para poder subir con ..
        var pending = new Stack<string>();
        Push(pending, name);
        var links = 0;
        try
        {
            while (true)
            {
                var part = pending.Count > 0 ? pending.Pop() : ".";
                if (part == "..")
                {
                    Leave(dirs, name);
                    continue;
                }
                var here = dirs.Count > 0 ? dirs.Peek() : root;
                if (Native.ReadLink(here, part) is { } target)
                {
                    Follow(pending, target, ++links, name);
                    continue;
                }
                // Si entretanto alguien lo cambia por un enlace, NoFollow hace que falle.
                if (pending.Count == 0) return Native.OpenAt(here, part, flags, name);
                dirs.Push(Native.OpenAt(here, part, Native.Directory, name));
            }
        }
        finally
        {
            foreach (var d in dirs) d.Dispose();
        }
    }

    /// <summary>Sube a la carpeta anterior, sin pasar de la raíz.</summary>
    private static void Leave(Stack<SafeFileHandle> dirs, string name)
    {
        if (!dirs.TryPop(out var dir)) throw Escapes(name);
        dir.Dispose();
    }

    /// <summary>Sigue por donde lleva un enlace; links son los que se han seguido, contando este.</summary>
    private static void Follow(Stack<string> pending, string target, int links, string name)
    {
        if (target.StartsWith('/')) throw Escapes(name);
        if (links > MaxLinks) throw new IOException($"demasiados enlaces simbólicos en {name}");
        Push(pending, target);
    }

    private static void Push(Stack<string> pending, string path)
    {
        foreach (var part in path.Split('/').Reverse())
        {
            if (part is not ("" or ".")) pending.Push(part);
        }
    }

    private static IOException Escapes(string name) => new($"{name} lleva fuera de la carpeta del stack");

    private static partial class Native
    {
        // Los de NoFollow y Directory dependen de la arquitectura.
        private static readonly bool arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm;
        private static readonly int noFollow = arm ? 0x8000 : 0x20000;
        private const int CloseOnExec = 0x80000;

        public const int ReadOnly = 0, WriteOnly = 1, Create = 0x40, Truncate = 0x200, NonBlock = 0x800, PathOnly = 0x200000;
        public static readonly int Directory = arm ? 0x4000 : 0x10000;

        private const int CurrentDirectory = -100, NoEntry = 2, OwnerReadWrite = 0b110_000_000;

        public static SafeFileHandle OpenAt(SafeFileHandle? dir, string part, int flags, string name)
        {
            // La raíz la elige Muelle, no el repositorio: esa sí puede ser un enlace.
            var follow = dir == null ? 0 : noFollow;
            using var cwd = new SafeFileHandle(CurrentDirectory, ownsHandle: false);
            var fd = openat(dir ?? cwd, part, flags | follow | CloseOnExec, OwnerReadWrite);
            if (fd < 0) throw Error(Marshal.GetLastPInvokeError(), name);
            return new SafeFileHandle(fd, ownsHandle: true);
        }

        public static void Unlink(SafeFileHandle dir, string part, string name)
        {
            if (unlinkat(dir, part, 0) != 0) throw Error(Marshal.GetLastPInvokeError(), name);
        }

        /// <summary>Adónde lleva un enlace, o null si no lo es.</summary>
        public static string? ReadLink(SafeFileHandle dir, string part)
        {
            Span<byte> target = stackalloc byte[4096];
            var n = (int)readlinkat(dir, part, target, (nuint)target.Length);
            return n < 0 ? null : System.Text.Encoding.UTF8.GetString(target[..n]);
        }

        private static IOException Error(int code, string name) => code == NoEntry
            ? new FileNotFoundException($"{name} no existe", name)
            : new IOException($"{name}: {Marshal.GetPInvokeErrorMessage(code)}", code);

        [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int openat(SafeFileHandle dir, string path, int flags, uint mode);

        [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int unlinkat(SafeFileHandle dir, string path, int flags);

        [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        private static partial nint readlinkat(SafeFileHandle dir, string path, Span<byte> target, nuint size);
    }
}
