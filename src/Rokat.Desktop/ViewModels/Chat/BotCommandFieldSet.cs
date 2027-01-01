using System.Collections.ObjectModel;
using System.Text.Json;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns the command parameter fields and preserves their edits while the command definition is unchanged.</summary>
internal sealed class BotCommandFieldSet
{
    private string? _signature;
    public ObservableCollection<BotInputFieldItem> Fields { get; } = [];

    public void Reset(Action onReset)
    {
        foreach (var field in Fields) field.Dispose();
        Fields.Clear();
        onReset();
        _signature = null;
    }

    public bool Replace(BotCommandChoice choice, Guid channelId, BotNativeInputService inputs,
        Action onReset, Action<BotInputFieldItem> configureField)
    {
        var signature = JsonSerializer.Serialize(new BotCommandFieldsFingerprint(choice.Source.InstallationId,
                choice.Source.Command.Key, choice.Source.Command.Parameters, channelId),
            RokatDesktopJsonContext.Default.BotCommandFieldsFingerprint);
        if (_signature == signature) return false;
        Reset(onReset);
        _signature = signature;
        foreach (var parameter in choice.Source.Command.Parameters ?? [])
        {
            var definition = new BotFormFieldDto(parameter.Name, parameter.Name, parameter.Type,
                parameter.Required, parameter.Description, MinLength: parameter.MinLength,
                MaxLength: parameter.MaxLength, MinNumber: parameter.MinNumber, MaxNumber: parameter.MaxNumber,
                MinValues: parameter.MinValues, MaxValues: parameter.MaxValues,
                SelectionFilter: parameter.SelectionFilter);
            var field = inputs.CreateField(definition, choice.Source.InstallationId, channelId,
                choice.Source.Command.Key, parameter: true, choices: parameter.Choices);
            configureField(field);
            Fields.Add(field);
        }

        return true;
    }
}
