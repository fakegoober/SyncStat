using System;
using System.Linq.Expressions;
using System.Reflection;

namespace SyncStat.Bindings;

/// <summary>
/// Thrown when an expected member is missing: the other plugin changed. The message
/// names the type and member, which is what the README's binding map lists.
/// </summary>
internal sealed class BindingException(string message) : Exception(message);

internal static class Reflect
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static FieldInfo Field(Type t, string name)
    {
        for (var cur = t; cur != null; cur = cur.BaseType)
        {
            var f = cur.GetField(name, Any | BindingFlags.DeclaredOnly);
            if (f != null) return f;
        }
        throw new BindingException($"field {t.FullName}.{name} not found");
    }

    public static PropertyInfo Prop(Type t, string name)
    {
        var p = t.GetProperty(name, Any);
        if (p == null || p.GetMethod == null) throw new BindingException($"property {t.FullName}.{name} not found");
        return p;
    }

    public static MethodInfo Method(Type t, string name)
    {
        var m = t.GetMethod(name, Any, Type.EmptyTypes);
        if (m == null) throw new BindingException($"method {t.FullName}.{name}() not found");
        return m;
    }

    public static MethodInfo Method(Type t, string name, params Type[] args)
    {
        var m = t.GetMethod(name, Any, args);
        if (m == null) throw new BindingException($"method {t.FullName}.{name}({string.Join(", ", Array.ConvertAll(args, a => a.Name))}) not found");
        return m;
    }

    public static Type TypeIn(Assembly asm, string fullName)
        => asm.GetType(fullName, throwOnError: false) ?? throw new BindingException($"type {fullName} not found in {asm.GetName().Name}");

    public static object? Read(object target, string fieldName) => Field(target.GetType(), fieldName).GetValue(target);

    /// <summary>Compiled getter: (object instance) => (object?)instance.Prop. Read-only.</summary>
    public static Func<object, object?> Getter(Type t, string propName)
    {
        var p = Prop(t, propName);
        var arg = Expression.Parameter(typeof(object), "o");
        var body = Expression.Convert(Expression.Property(Expression.Convert(arg, p.DeclaringType!), p), typeof(object));
        return Expression.Lambda<Func<object, object?>>(body, arg).Compile();
    }

    public static long AsLong(object? v) => v switch
    {
        null => -1,
        long l => l,
        int i => i,
        uint u => u,
        ulong ul => (long)ul,
        IntPtr ptr => (long)ptr,
        _ => -1,
    };
}
