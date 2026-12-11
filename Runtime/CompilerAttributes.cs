using System;

namespace System.Runtime.CompilerServices;

// The Unity player ships a trimmed CoreLib. Roslyn needs these metadata attributes
// when compiling against the player's reference set.
[AttributeUsage(AttributeTargets.All, AllowMultiple = false)]
internal sealed class NullableAttribute : Attribute
{
    public NullableAttribute(byte flag) { }
    public NullableAttribute(byte[] flags) { }
}

[AttributeUsage(AttributeTargets.All, AllowMultiple = false)]
internal sealed class NullableContextAttribute : Attribute
{
    public NullableContextAttribute(byte flag) { }
}
