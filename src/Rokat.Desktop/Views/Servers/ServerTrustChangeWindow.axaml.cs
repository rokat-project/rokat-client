using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Rokat.Client.Core.Connections;
using Serilog;

namespace Rokat.Desktop.Views.Servers;

/// <summary>Asks before replacing a saved server identity, with cancellation as the keyboard default.</summary>
public sealed partial class ServerTrustChangeWindow : Window
{
    public string ServerAddress { get; }
    public string OldFingerprint { get; }
    public string NewFingerprint { get; }
    public bool CanReplace { get; }
    public string OldFingerprintDisplay => GroupFingerprint(OldFingerprint);
    public string NewFingerprintDisplay => GroupFingerprint(NewFingerprint);

    public ServerTrustChangeWindow() : this(string.Empty, string.Empty, string.Empty, false)
    {
    }

    public ServerTrustChangeWindow(ServerTrustChange change) : this(
        change.Candidate.Address.AbsoluteUri, change.PreviousFingerprint, change.CandidateFingerprint, change.CanReplace)
    {
    }

    private ServerTrustChangeWindow(string address, string previousFingerprint, string candidateFingerprint, bool canReplace)
    {
        ServerAddress = address;
        OldFingerprint = previousFingerprint;
        NewFingerprint = candidateFingerprint;
        CanReplace = canReplace;
        InitializeComponent();
        DataContext = this;
        Opened += (_, _) => CancelButton.Focus();
    }

    /// <summary>Shows one modal review; cancellation or closing the owner never constitutes consent.</summary>
    public async Task<bool> ShowConfirmationAsync(Window owner, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var resultTask = ShowDialog<bool>(owner);
        await using var registration = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible) Close(false);
        }));
        var result = await resultTask;
        token.ThrowIfCancellationRequested();
        return result && CanReplace;
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    private void OnContinue(object? sender, RoutedEventArgs e)
    {
        if (CanReplace) Close(true);
    }

    private async void OnCopyPrevious(object? sender, RoutedEventArgs e) => await CopyFingerprintAsync(OldFingerprint);
    private async void OnCopyCandidate(object? sender, RoutedEventArgs e) => await CopyFingerprintAsync(NewFingerprint);

    // Break only between groups of octets. The copy actions retain the canonical exact value.
    private static string GroupFingerprint(string value) =>
        string.Join(": ", value.Split(':').Chunk(8).Select(group => string.Join(":", group)));

    private async Task CopyFingerprintAsync(string fingerprint)
    {
        try
        {
            var clipboard = Clipboard ?? throw new InvalidOperationException("Clipboard is unavailable.");
            await clipboard.SetTextAsync(fingerprint);
            ClipboardError.IsVisible = false;
        }
        catch (Exception error)
        {
            Log.Debug(error, "Could not copy server identity fingerprint");
            ClipboardError.IsVisible = true;
        }
    }
}
