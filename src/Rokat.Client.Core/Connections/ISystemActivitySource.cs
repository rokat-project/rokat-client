namespace Rokat.Client.Core.Connections;

/// <summary>Reads current OS input inactivity without exposing platform APIs to shared client logic.</summary>
public interface ISystemActivitySource
{
    TimeSpan? GetIdleTime();
}
