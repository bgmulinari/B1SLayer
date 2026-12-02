#if NETSTANDARD2_0
namespace System.Diagnostics.CodeAnalysis;

/// <summary>
///     Tells the compiler that a parameter isn't null when the method returns the given value. .NET Standard 2.0 has no
///     such attribute of its own, and the compiler accepts one declared by the assembly.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter)]
internal sealed class NotNullWhenAttribute(bool returnValue) : Attribute
{
    public bool ReturnValue { get; } = returnValue;
}
#endif
