using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Servers;

/// <summary>Edits the shared Network quota without rounding saved bytes when the display unit changes.</summary>
public sealed class NetworkQuotaViewModel(Action changed) : ObservableObject
{
    private const long Megabyte = 1L << 20;
    private const long Gigabyte = 1L << 30;
    private int _unitIndex;
    private decimal? _value = 100;
    private bool _updating;

    public bool HasError => Bytes == 0;
    public long Bytes { get; private set; } = 100 * Megabyte;
    private decimal Multiplier => _unitIndex == 1 ? Gigabyte : Megabyte;
    public decimal Maximum => long.MaxValue / Multiplier;
    public decimal Minimum => 1m / Multiplier;

    public int UnitIndex
    {
        get => _unitIndex;
        set
        {
            if (_updating || HasError || value is not (0 or 1) || value == _unitIndex) return;
            Update(Bytes, value);
        }
    }

    public decimal? Value
    {
        get => _value;
        set
        {
            if (_updating || value == _value) return;
            _value = value;
            Bytes = value is not { } amount || amount < Minimum || amount > Maximum ? 0
                : amount == Maximum ? long.MaxValue
                : (long)decimal.Ceiling(amount * Multiplier);
            OnPropertyChanged();
            OnPropertyChanged(nameof(Bytes));
            OnPropertyChanged(nameof(HasError));
            changed();
        }
    }

    public void Load(long bytes) => Update(bytes, bytes >= Gigabyte ? 1 : 0);

    private void Update(long bytes, int unit)
    {
        _updating = true;
        try
        {
            Bytes = bytes;
            _unitIndex = unit;
            _value = bytes / Multiplier;
            OnPropertyChanged(nameof(UnitIndex));
            OnPropertyChanged(nameof(Maximum));
            OnPropertyChanged(nameof(Minimum));
            OnPropertyChanged(nameof(Value));
            OnPropertyChanged(nameof(Bytes));
            OnPropertyChanged(nameof(HasError));
        }
        finally { _updating = false; }
    }

    internal static TextValue Format(long bytes) => bytes switch
    {
        >= Gigabyte => TextValue.Resource("NetworkSizeGigabytes", bytes / (decimal)Gigabyte),
        >= Megabyte => TextValue.Resource("NetworkSizeMegabytes", bytes / (decimal)Megabyte),
        >= 1024 => TextValue.Resource("NetworkSizeKilobytes", bytes / 1024m),
        _ => TextValue.Resource("UiBytes", bytes)
    };
}
