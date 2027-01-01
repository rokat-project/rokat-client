namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Maintains bounded metric samples for one server process.</summary>
internal sealed class AdministrationMetricsHistory
{
    private IReadOnlyList<ServerMetricsSnapshotDto> _samples = [];
    public Guid? Process { get; private set; }
    public long? LastSequence => _samples is [.., { Sequence: var sequence }] ? sequence : null;

    public void Clear()
    {
        Process = null;
        _samples = [];
    }

    public void SelectProcess(Guid process)
    {
        if (Process == process) return;
        Clear();
        Process = process;
    }

    public void Apply(ServerMetricsPageResponse page)
    {
        if (page.ResetRequired || page.ProcessInstanceId != Process)
        {
            Process = page.ProcessInstanceId;
            _samples = page.Samples;
            return;
        }

        _samples = (ServerMetricsSnapshotDto[])[.. _samples.Concat(page.Samples).DistinctBy(sample => sample.Sequence)
            .OrderBy(sample => sample.Sequence).TakeLast(1000)];
    }

    public IReadOnlyList<ServerMetricsSnapshotDto> ForPeriod(string? period, DateTimeOffset now)
    {
        var since = period switch
        {
            "quarter" => now.AddMinutes(-15),
            "all" => DateTimeOffset.MinValue,
            _ => now.AddHours(-1)
        };
        return (ServerMetricsSnapshotDto[])[.. _samples.Where(sample => sample.CollectedAt >= since)];
    }
}
