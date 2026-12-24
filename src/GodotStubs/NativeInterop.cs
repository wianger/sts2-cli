namespace Godot.NativeInterop;

using Godot;

public static class VariantUtils
{
    public static T ConvertTo<T>(Variant v) => default!;
    public static Variant CreateFrom<T>(T value) => new Variant(value);
}

// Low-level native interop types used in generated bridge code
public struct godot_string_name { }
public struct godot_variant { }
public struct godot_bool { }

// NativeVariantPtrArgs - used in signal dispatch bridge
public readonly struct NativeVariantPtrArgs
{
    public readonly ref godot_variant this[int index] => ref System.Runtime.CompilerServices.Unsafe.NullRef<godot_variant>();
    public int Count => 0;
}
