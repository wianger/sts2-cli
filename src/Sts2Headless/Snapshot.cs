using System.Reflection;
using System.Reflection.Emit;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;

namespace Sts2Headless;

/// <summary>
/// A copy of the engine's whole mutable state that can be written back any number of times.
/// <para>
/// It starts at the static fields of the game and of this adapter, follows every reference, and keeps a shallow
/// copy of each object found. Restoring puts the old field values back into the same objects. As no object is
/// replaced, references, event handlers and effects that wait for the player (tasks and their continuations)
/// stay valid. Take and restore snapshots only while the engine waits for input and no other thread runs its code.
/// </para>
/// </summary>
internal sealed class Snapshot
{
    private static readonly Dictionary<int, Snapshot> Taken = [];
    private static int _lastId;

    private readonly List<(object Original, object Copy, Action<object, object> CopyFields)> _objects = [];
    private readonly object?[] _statics;

    private static readonly Dictionary<Type, Plan?> Plans = [];
    private static readonly Func<object, object> Clone =
        typeof(object).GetMethod("MemberwiseClone", Private)!.CreateDelegate<Func<object, object>>();
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags Fields = Private | BindingFlags.Public | BindingFlags.DeclaredOnly;

    // UI, tools and lookup tables. Some of these classes cannot even be initialized without Godot.
    private static readonly string[] Ignored =
    [
        ".Nodes", ".addons", ".RichTextTags", ".Assets", ".Audio", ".AutoSlay", ".ControllerInput", ".Debug",
        ".DevConsole", ".Platform", ".Timeline", ".Multiplayer.Serialization", ".Multiplayer.Transport",
    ];

    private static readonly FieldInfo[] StaticFields = FindStaticFields();

    /// <summary>What to do with the objects of a type. Types without a plan are not followed.</summary>
    private sealed record Plan(Action<object, Walker> Visit, Action<object, object>? CopyFields);

    private sealed class Walker(Snapshot snapshot)
    {
        private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);
        private readonly Stack<(object, Plan)> _open = new();

        public void Add(object? item)
        {
            if (item == null || PlanFor(item.GetType()) is not { } plan) return;
            // The game's model database never changes; runs work with mutable clones.
            if (item is AbstractModel { IsMutable: false } || !_seen.Add(item)) return;
            _open.Push((item, plan));
        }

        public void Run()
        {
            while (_open.TryPop(out var next))
            {
                var (item, plan) = next;
                if (plan.CopyFields != null)
                {
                    var copy = Clone(item);
                    GC.SuppressFinalize(copy);
                    snapshot._objects.Add((item, copy, plan.CopyFields));
                }
                plan.Visit(item, this);
            }
        }
    }

    /// <summary>Take a snapshot and return its ID.</summary>
    public static int Take()
    {
        Taken[++_lastId] = new Snapshot();
        return _lastId;
    }

    /// <summary>Go back to a snapshot, which stays available. False if there is no such snapshot.</summary>
    public static bool Restore(int id)
    {
        if (!Taken.TryGetValue(id, out var snapshot)) return false;
        snapshot.Restore();
        return true;
    }

    public static bool Drop(int id) => Taken.Remove(id);

    public static void DropAll() => Taken.Clear();

    private Snapshot()
    {
        var walker = new Walker(this);
        _statics = new object?[StaticFields.Length];
        for (var i = 0; i < StaticFields.Length; i++)
            walker.Add(_statics[i] = StaticFields[i].GetValue(null));
        walker.Run();
    }

    private void Restore()
    {
        for (var i = 0; i < StaticFields.Length; i++)
            if (!StaticFields[i].IsInitOnly) StaticFields[i].SetValue(null, _statics[i]);
        foreach (var (original, copy, copyFields) in _objects)
            copyFields(original, copy);
    }

    private static FieldInfo[] FindStaticFields() =>
        new[] { typeof(AbstractModel).Assembly, typeof(Snapshot).Assembly }
            .SelectMany(LoadableTypes)
            .Where(type => type.Namespace is { } name && (name.StartsWith("MegaCrit.") || name == nameof(Sts2Headless))
                && !Ignored.Any(name.Contains) && !type.ContainsGenericParameters
                && !type.Name.StartsWith('<') // cached lambdas
                && !IsConstant(type))
            .SelectMany(type => type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic
                | BindingFlags.DeclaredOnly))
            .Where(field => !field.IsLiteral && !(field.IsInitOnly && IsConstant(field.FieldType)))
            .ToArray();

    /// <summary>All types except the UI classes that need parts of Godot missing in the stubs.</summary>
    private static IEnumerable<Type> LoadableTypes(Assembly assembly)
    {
        try { return assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.OfType<Type>(); }
    }

    /// <summary>Types whose values never change, or that belong to the runtime and not to the game.</summary>
    private static bool IsConstant(Type type)
    {
        if (type.IsArray) return false;
        if (type.IsPrimitive || type.IsEnum || type.IsPointer) return true;
        if (type == typeof(ModelId) || type == typeof(ModelDb) || type == typeof(LocTable) || type == typeof(Snapshot)
            || type == typeof(Godot.StringName))
            return true;
        if (type.Assembly == typeof(AbstractModel).Assembly || type.Assembly == typeof(Snapshot).Assembly
            || type.Assembly == typeof(Godot.GodotObject).Assembly)
            return false;
        return type.Namespace switch
        {
            "System" => type == typeof(string) || typeof(MemberInfo).IsAssignableFrom(type)
                || type.IsValueType && !type.IsGenericType,
            "System.Collections" or "System.Collections.Generic" or "System.Collections.Concurrent"
                or "System.Collections.ObjectModel" or "System.Linq"
                or "System.Threading.Tasks" or "System.Runtime.CompilerServices" => false,
            // Threads, timers and locks have no meaning in another moment; cancellations do.
            "System.Threading" => !(type.DeclaringType ?? type).Name.StartsWith("CancellationToken")
                && type != typeof(SynchronizationContext) && type != typeof(SemaphoreSlim),
            _ => true,
        };
    }

    private static Plan? PlanFor(Type type)
    {
        if (!Plans.TryGetValue(type, out var plan))
            Plans[type] = plan = type == typeof(object) || IsConstant(type) ? null : MakePlan(type);
        return plan;
    }

    private static Plan MakePlan(Type type)
    {
        if (typeof(Delegate).IsAssignableFrom(type))
            return new Plan((item, walker) =>
            {
                var call = (Delegate)item;
                if (call.HasSingleTarget) walker.Add(call.Target);
                else foreach (var single in call.GetInvocationList()) walker.Add(single);
            }, null);
        if (type.IsArray)
        {
            var element = type.GetElementType()!;
            return new Plan(IsConstant(element) ? (_, _) => { } : ArrayVisitor(element),
                (original, copy) => Array.Copy((Array)copy, (Array)original, ((Array)copy).Length));
        }
        return new Plan(ObjectVisitor(type), type.IsValueType ? null : FieldCopier(type));
    }

    private static readonly MethodInfo AddMethod = typeof(Walker).GetMethod(nameof(Walker.Add))!;

    private static (DynamicMethod, ILGenerator) Method(string name, params Type[] args)
    {
        var method = new DynamicMethod(name, typeof(void), args, typeof(Snapshot).Module, skipVisibility: true);
        return (method, method.GetILGenerator());
    }

    private static IEnumerable<FieldInfo> FieldsOf(Type type)
    {
        for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            foreach (var field in t.GetFields(Fields))
                yield return field;
    }

    private static Action<object, object> FieldCopier(Type type)
    {
        var (method, il) = Method("CopyFields", typeof(object), typeof(object));
        foreach (var field in FieldsOf(type))
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Stfld, field);
        }
        il.Emit(OpCodes.Ret);
        return method.CreateDelegate<Action<object, object>>();
    }

    private static Action<object, Walker> ObjectVisitor(Type type)
    {
        var (method, il) = Method("Visit", typeof(object), typeof(Walker));
        VisitFields(il, type, () =>
        {
            il.Emit(OpCodes.Ldarg_0);
            if (type.IsValueType) il.Emit(OpCodes.Unbox, type);
        });
        il.Emit(OpCodes.Ret);
        return method.CreateDelegate<Action<object, Walker>>();
    }

    /// <summary>Pass every reference in the fields to the walker, also those inside of struct fields.</summary>
    private static void VisitFields(ILGenerator il, Type type, Action loadOwner)
    {
        foreach (var field in FieldsOf(type))
        {
            if (IsConstant(field.FieldType)) continue;
            if (field.FieldType.IsValueType)
            {
                VisitFields(il, field.FieldType, () =>
                {
                    loadOwner();
                    il.Emit(OpCodes.Ldflda, field);
                });
                continue;
            }
            il.Emit(OpCodes.Ldarg_1);
            loadOwner();
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Callvirt, AddMethod);
        }
    }

    private static Action<object, Walker> ArrayVisitor(Type element)
    {
        if (!element.IsValueType)
            return (item, walker) =>
            {
                foreach (var entry in (Array)item) walker.Add(entry);
            };
        var (method, il) = Method("VisitArray", typeof(object), typeof(Walker));
        var index = il.DeclareLocal(typeof(int));
        var next = il.DefineLabel();
        var end = il.DefineLabel();
        il.MarkLabel(next);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Bge, end);
        VisitFields(il, element, () =>
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldelema, element);
        });
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Br, next);
        il.MarkLabel(end);
        il.Emit(OpCodes.Ret);
        return method.CreateDelegate<Action<object, Walker>>();
    }
}
