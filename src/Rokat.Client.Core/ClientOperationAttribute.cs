namespace Rokat.Client.Core;

/// <summary>Records a client operation at its Desktop entry point for CLI parity validation.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class ClientOperationAttribute(string command) : Attribute
{
    public string Command { get; } = command;
    public string? GraphicalOnlyReason { get; init; }
}
