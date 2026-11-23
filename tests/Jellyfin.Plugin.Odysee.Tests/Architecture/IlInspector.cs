using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace Jellyfin.Plugin.Odysee.Tests.Architecture;

/// <summary>
/// Lecture minimale de l'IL des méthodes, pour voir les dépendances dans les corps de méthodes (pas seulement dans les
/// signatures) et les chaînes littérales (<c>ldstr</c>).
/// </summary>
internal static class IlInspector
{
    private const BindingFlags AllDeclared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
        | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Dictionary<short, OpCode> _opCodes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => o.Value);

    public static Assembly PluginAssembly => typeof(Jellyfin.Plugin.Odysee.Plugin).Assembly;

    public static IEnumerable<Type> PluginTypes()
        => PluginAssembly.GetTypes().Where(t => t.Namespace?.StartsWith("Jellyfin.Plugin.Odysee", StringComparison.Ordinal) == true);

    public static IEnumerable<MethodBase> DeclaredMethods(Type type)
        => type.GetMethods(AllDeclared).Cast<MethodBase>().Concat(type.GetConstructors(AllDeclared));

    /// <summary>Énumère (code opération, opérande résolu) d'une méthode.</summary>
    public static IEnumerable<(OpCode OpCode, object? Operand)> Instructions(MethodBase method)
    {
        var body = method.GetMethodBody();
        var il = body?.GetILAsByteArray();
        if (il is null)
        {
            yield break;
        }

        var module = method.Module;
        var typeArgs = method.DeclaringType is { IsGenericType: true } dt ? dt.GetGenericArguments() : null;
        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var position = 0;
        while (position < il.Length)
        {
            short value = il[position++];
            if (value == 0xFE)
            {
                value = (short)(0xFE00 | il[position++]);
            }

            var opCode = _opCodes[value];
            object? operand = null;
            switch (opCode.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    position += 1;
                    break;
                case OperandType.InlineVar:
                    position += 2;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    position += 8;
                    break;
                case OperandType.InlineSwitch:
                    var count = BitConverter.ToInt32(il, position);
                    position += 4 + (4 * count);
                    break;
                case OperandType.InlineString:
                    operand = module.ResolveString(BitConverter.ToInt32(il, position));
                    position += 4;
                    break;
                case OperandType.InlineMethod:
                case OperandType.InlineField:
                case OperandType.InlineType:
                case OperandType.InlineTok:
                    operand = TryResolve(module, BitConverter.ToInt32(il, position), typeArgs, methodArgs);
                    position += 4;
                    break;
                default:
                    position += 4;
                    break;
            }

            yield return (opCode, operand);
        }
    }

    /// <summary>Tous les types référencés par un type : signatures, attributs et corps de méthodes.</summary>
    public static HashSet<Type> ReferencedTypes(Type type)
    {
        var result = new HashSet<Type>();
        void Add(Type? t)
        {
            if (t is null)
            {
                return;
            }

            if (t.HasElementType)
            {
                Add(t.GetElementType());
                return;
            }

            if (t.IsGenericType && !t.IsGenericTypeDefinition)
            {
                Add(t.GetGenericTypeDefinition());
                foreach (var arg in t.GetGenericArguments())
                {
                    Add(arg);
                }

                return;
            }

            if (!t.IsGenericParameter)
            {
                result.Add(t);
            }
        }

        void AddAttributes(IEnumerable<CustomAttributeData> attributes)
        {
            foreach (var attribute in attributes)
            {
                Add(attribute.AttributeType);
                foreach (var arg in attribute.ConstructorArguments.Concat(attribute.NamedArguments.Select(n => n.TypedValue)))
                {
                    if (arg.Value is Type typeArg)
                    {
                        Add(typeArg);
                    }
                }
            }
        }

        Add(type.BaseType);
        foreach (var i in type.GetInterfaces())
        {
            Add(i);
        }

        AddAttributes(type.CustomAttributes);
        foreach (var field in type.GetFields(AllDeclared))
        {
            Add(field.FieldType);
            AddAttributes(field.CustomAttributes);
        }

        foreach (var property in type.GetProperties(AllDeclared))
        {
            Add(property.PropertyType);
            AddAttributes(property.CustomAttributes);
        }

        foreach (var method in DeclaredMethods(type))
        {
            AddAttributes(method.CustomAttributes);
            if (method is MethodInfo mi)
            {
                Add(mi.ReturnType);
            }

            foreach (var parameter in method.GetParameters())
            {
                Add(parameter.ParameterType);
            }

            foreach (var local in method.GetMethodBody()?.LocalVariables ?? (IList<LocalVariableInfo>)Array.Empty<LocalVariableInfo>())
            {
                Add(local.LocalType);
            }

            foreach (var (_, operand) in Instructions(method))
            {
                switch (operand)
                {
                    case Type t:
                        Add(t);
                        break;
                    case MethodBase m:
                        Add(m.DeclaringType);
                        if (m is MethodInfo rm)
                        {
                            Add(rm.ReturnType);
                            if (rm.IsGenericMethod)
                            {
                                foreach (var g in rm.GetGenericArguments())
                                {
                                    Add(g);
                                }
                            }
                        }

                        foreach (var p in m.GetParameters())
                        {
                            Add(p.ParameterType);
                        }

                        break;
                    case FieldInfo f:
                        Add(f.DeclaringType);
                        Add(f.FieldType);
                        break;
                }
            }
        }

        return result;
    }

    private static MemberInfo? TryResolve(Module module, int token, Type[]? typeArgs, Type[]? methodArgs)
    {
        try
        {
            return module.ResolveMember(token, typeArgs, methodArgs);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
