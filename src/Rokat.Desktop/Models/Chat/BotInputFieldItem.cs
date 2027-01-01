using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Core.Files;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Owns native bot input, bounded selection, validation and cancellable scoped resource lookup.</summary>
public sealed partial class BotInputFieldItem : ObservableObject, IDisposable
{
    private readonly Func<string, int, CancellationToken, Task<BotSelectionPageDto>>? _query;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _searchLifetime;
    private readonly Dictionary<string, BotInputChoiceItem> _selected = new(StringComparer.Ordinal);
    private string _text = string.Empty;
    private bool _checked;
    [ObservableProperty] public partial string Error { get; private set; } = string.Empty;
    [ObservableProperty] public partial bool Loading { get; private set; }
    [ObservableProperty] public partial bool HasMore { get; private set; }
    [ObservableProperty] public partial bool Enabled { get; set; } = true;
    private int _nextOffset;
    public BotFormFieldDto Definition { get; }
    private bool IsParameter { get; }
    private IReadOnlyList<BotCommandChoiceDto>? ParameterChoices { get; }
    public ObservableCollection<BotInputChoiceItem> Choices { get; } = [];
    public ObservableCollection<FileAttachmentDraft> Files { get; } = [];
    internal Dictionary<Guid, Guid> UploadedFiles { get; } = [];
    internal CancellationToken LifetimeToken => _lifetime.Token;
    public Action? Changed { get; set; }
    public Func<BotInputFieldItem, IEnumerable<string>, Task>? SelectFiles { get; set; }
    public string Key => Definition.Key;
    public string Label => Definition.Label + (Definition.Required ? " *" : string.Empty);
    public string Description => Definition.Description ?? string.Empty;

    public string Placeholder => Definition.Placeholder ??
                                 (Definition.Type == "datetime" ? Strings.Get("BotDateTimeHint") : string.Empty);

    public string Type => Definition.Type;
    public bool IsResource => Type is "user" or "role" or "channel";
    public bool IsChoice => IsResource || Type == "select" || ParameterChoices is { Count: > 0 };
    public bool IsAttachment => Type == "attachment";
    public int MaximumValues => Math.Max(1, Definition.MaxValues);

    public string SelectionText => string.Format(Strings.Culture, Strings.Get("BotInputSelectedCount"), _selected.Count,
        Math.Max(Definition.MinValues, Definition.Required ? 1 : 0), MaximumValues);

    public string ConstraintText => Type switch
    {
        "integer" or "number" => string.Format(Strings.Culture, Strings.Get("BotInputNumericRange"),
            Definition.MinNumber?.ToString(Strings.Culture) ?? "−∞",
            Definition.MaxNumber?.ToString(Strings.Culture) ?? "+∞"),
        "text" or "multiline" or "string" => string.Format(Strings.Culture, Strings.Get("BotInputTextRange"),
            Definition.MinLength ?? 0, Definition.MaxLength ?? 4000),
        _ => string.Empty
    };

    public string SelectedNames => string.Join(", ", _selected.Values.Select(choice => choice.Label));

    public string Text
    {
        get => _text;
        set
        {
            if (SetProperty(ref _text, value)) OnInputChanged();
        }
    }

    public bool Checked
    {
        get => _checked;
        set
        {
            if (SetProperty(ref _checked, value)) OnInputChanged();
        }
    }

    public bool HasFiles => Files.Count > 0;

    public BotInputFieldItem(BotFormFieldDto definition, bool isParameter = false,
        IReadOnlyList<BotCommandChoiceDto>? parameterChoices = null,
        Func<string, int, CancellationToken, Task<BotSelectionPageDto>>? query = null)
    {
        Definition = definition;
        IsParameter = isParameter;
        ParameterChoices = parameterChoices;
        _query = query;
        foreach (var option in definition.Options ?? [])
            Choices.Add(new BotInputChoiceItem(option.Label,
                JsonSerializer.SerializeToElement(option.Value, RokatDesktopJsonContext.Default.String)));
        foreach (var option in parameterChoices ?? []) Choices.Add(new BotInputChoiceItem(option.Label, option.Value));
        if (definition.InitialValue is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } initial)
        {
            if (Type == "boolean") _checked = initial.ValueKind == JsonValueKind.True;
            else if (IsChoice)
                foreach (var value in initial.ValueKind == JsonValueKind.Array
                             ? initial.EnumerateArray().ToArray()
                             : [initial])
                {
                    var choice = Choices.FirstOrDefault(option => option.Value.GetRawText() == value.GetRawText()) ??
                                 new BotInputChoiceItem(value.ToString(), value);
                    _selected[choice.Id] = choice;
                }
            else
                _text = initial.ValueKind == JsonValueKind.String
                    ? initial.GetString() ?? string.Empty
                    : initial.ToString();
        }

        Files.CollectionChanged += (_, args) =>
        {
            foreach (var removed in args.OldItems?.OfType<FileAttachmentDraft>() ?? [])
                UploadedFiles.Remove(removed.DraftId);
            OnPropertyChanged(nameof(HasFiles));
            OnInputChanged();
        };
    }

    public bool IsSelected(BotInputChoiceItem choice)
    {
        return _selected.ContainsKey(choice.Id);
    }

    public bool Select(BotInputChoiceItem choice, bool selected)
    {
        if (!Enabled) return IsSelected(choice);
        if (selected && !_selected.ContainsKey(choice.Id) && _selected.Count >= MaximumValues)
        {
            if (MaximumValues == 1)
            {
                _selected.Clear();
            }
            else
            {
                Error = Strings.Get("BotInputSelectionLimit");
                return false;
            }
        }

        if (selected) _selected[choice.Id] = choice;
        else _selected.Remove(choice.Id);
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(SelectedNames));
        OnInputChanged();
        return IsSelected(choice);
    }

    public void ClearSelection()
    {
        if (!Enabled) return;
        _selected.Clear();
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(SelectedNames));
        OnInputChanged();
    }

    private void OnInputChanged()
    {
        Error = string.Empty;
        Changed?.Invoke();
    }

    public void SetError(string text)
    {
        Error = text;
    }

    private void CancelSearch()
    {
        _searchLifetime?.Cancel();
        _searchLifetime?.Dispose();
    }

    public async Task SearchAsync(string query, bool more = false)
    {
        if (_query is null || !Enabled) return;
        CancelSearch();
        var request = _searchLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = request.Token;
        Loading = true;
        Error = string.Empty;
        try
        {
            if (!more) await Task.Delay(250, ct);
            var page = await _query(query, more ? _nextOffset : 0, ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(request, _searchLifetime) || !Enabled) return;
            if (!more) Choices.Clear();
            foreach (var option in page.Items)
            {
                var choice = new BotInputChoiceItem(option.Name,
                    JsonSerializer.SerializeToElement(option.Id, RokatDesktopJsonContext.Default.Guid));
                if (Choices.All(existing => existing.Id != choice.Id)) Choices.Add(choice);
                if (_selected.ContainsKey(choice.Id)) _selected[choice.Id] = choice;
            }

            HasMore = page.HasMore;
            _nextOffset = page.NextOffset;
            OnPropertyChanged(nameof(SelectedNames));
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (!ct.IsCancellationRequested) Error = Strings.Get("BotInputLookupFailed");
        }
        finally
        {
            if (ReferenceEquals(request, _searchLifetime)) Loading = false;
        }
    }

    public bool TryRead(out JsonElement? value)
    {
        value = null;
        Error = string.Empty;
        if (IsChoice || IsAttachment)
        {
            if (!IsResource && !IsAttachment &&
                _selected.Values.Any(selected => Choices.All(choice => choice.Id != selected.Id)))
                return Invalid("BotInputSelectionInvalid");
            var count = IsAttachment ? Files.Count : _selected.Count;
            if (count == 0 && !Definition.Required) return true;
            var minimum = Math.Max(Definition.MinValues, Definition.Required ? 1 : 0);
            if (count < minimum || count > MaximumValues) return Invalid("BotInputSelectionInvalid");
            if (count == 0) return true;
            var values = IsAttachment
                ? Files.Select(file => JsonSerializer.SerializeToElement(
                    UploadedFiles.GetValueOrDefault(file.DraftId), RokatDesktopJsonContext.Default.Guid))
                    .ToArray()
                : _selected.Values.Select(choice => choice.Value).ToArray();
            value = IsParameter && MaximumValues == 1
                ? values[0]
                : JsonSerializer.SerializeToElement(values, RokatDesktopJsonContext.Default.JsonElementArray);
            return true;
        }

        if (Type == "boolean")
        {
            value = JsonSerializer.SerializeToElement(Checked, RokatDesktopJsonContext.Default.Boolean);
            return true;
        }

        if (string.IsNullOrWhiteSpace(Text)) return !Definition.Required || Invalid("BotInputRequired");
        switch (Type)
        {
            case "text" or "multiline" or "string":
                if (Text.Length < (Definition.MinLength ?? 0) || Text.Length > (Definition.MaxLength ?? 4000))
                    return Invalid("BotInputLengthInvalid");
                value = JsonSerializer.SerializeToElement(Text, RokatDesktopJsonContext.Default.String);
                return true;
            case "datetime":
                {
                    if (!DateTimeOffset.TryParse(Text, Strings.Culture, DateTimeStyles.AllowWhiteSpaces, out var date))
                        return Invalid("BotInputDateInvalid");
                    value = JsonSerializer.SerializeToElement(date.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                        RokatDesktopJsonContext.Default.String);
                    return true;
                }
            case "integer":
                {
                    if (!long.TryParse(Text, NumberStyles.Integer, Strings.Culture, out var integer) ||
                        integer < Definition.MinNumber ||
                        integer > Definition.MaxNumber) return Invalid("BotInputNumberInvalid");
                    value = JsonSerializer.SerializeToElement(integer, RokatDesktopJsonContext.Default.Int64);
                    return true;
                }
        }

        if (Type != "number") return Invalid("BotInputUnsupported");

        if ((!double.TryParse(Text, NumberStyles.Float, Strings.Culture, out var number) &&
             !double.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)) ||
            !double.IsFinite(number) || number < Definition.MinNumber || number > Definition.MaxNumber)
            return Invalid("BotInputNumberInvalid");
        value = JsonSerializer.SerializeToElement(number, RokatDesktopJsonContext.Default.Double);
        return true;
    }

    private bool Invalid(string key)
    {
        Error = Strings.Get(key);
        return false;
    }

    public void Dispose()
    {
        Enabled = false;
        _lifetime.Cancel();
        CancelSearch();
        _lifetime.Dispose();
        Text = string.Empty;
        _selected.Clear();
        Choices.Clear();
        Files.Clear();
        UploadedFiles.Clear();
    }
}

public sealed record BotInputChoiceItem(string Label, JsonElement Value)
{
    public string Id => Value.GetRawText();
}
