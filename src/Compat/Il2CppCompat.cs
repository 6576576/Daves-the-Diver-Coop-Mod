// Mono port compatibility layer.
//
// The mod was written for the IL2CPP build of the game (BepInEx 6 + Il2CppInterop). Steam build
// 27054572 (2026-12) ships a Mono build: real .NET types, no Il2CppInterop. Rather than rewrite
// every file, this file supplies the few Il2CppInterop names the mod used, mapped to plain .NET:
//
//   Il2CppSystem.X            -> System.X          (global alias below)
//   Il2CppType.Of<T>()        -> typeof(T)
//   obj.TryCast<T>()          -> obj as T
//   obj.Cast<T>()             -> (T)obj
//   obj.GetIl2CppType()       -> obj.GetType()
//   obj.Pointer               -> obj.Ptr()  : a stable, unique per-object id (was the native pointer;
//                                             only used for identity checks and dictionary keys)
global using Il2CppSystem = System;

using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Il2CppInterop.Runtime
{
    public static class Il2CppType
    {
        public static Type Of<T>() => typeof(T);
    }
}

namespace Il2CppInterop.Runtime.InteropTypes { internal static class _Empty { } }
namespace Il2CppInterop.Runtime.InteropTypes.Arrays { internal static class _Empty { } }
namespace Il2CppInterop.Runtime.Injection { internal static class _Empty { } }

public static class Il2CppCompat
{
    public static T TryCast<T>(this object o) where T : class => o as T;

    public static T Cast<T>(this object o) where T : class => (T)o;

    public static Type GetIl2CppType(this object o) => o?.GetType();

    private sealed class Id
    {
        internal readonly IntPtr Value;
        internal Id(IntPtr v) => Value = v;
    }

    private static readonly ConditionalWeakTable<object, Id> _ids = new();
    private static long _next = 0x10000;

    /// <summary>Stable unique id for an object (IntPtr.Zero for null). Replaces Il2CppObjectBase.Pointer.</summary>
    public static IntPtr Ptr(this object o)
    {
        if (o == null)
            return IntPtr.Zero;
        return _ids.GetValue(o, _ => new Id(new IntPtr(Interlocked.Increment(ref _next)))).Value;
    }
}
