namespace Rokat.Desktop.Infrastructure.Presentation;

/// <summary>Bridges task-returning operations to synchronous UI events.</summary>
internal static class UiEvent
{
    // At the event boundary async void reports failures to the original synchronization
    // context, including unexpected cancellation. Keep the continuation on that context.
    public static async void Observe(Task operation) => await operation;
}
