using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Models.Video;

namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Keeps capture selection, preview and audio in one preparation panel until explicit publication.</summary>
public sealed partial class VideoViewModel
{
    private bool CanConfirmPublish()
    {
        return IsPublishPanelOpen && StartPublishCommand.CanExecute(null);
    }

    [RelayCommand(CanExecute = nameof(CanConfirmPublish))]
    private Task ConfirmPublishAsync()
    {
        return CanConfirmPublish()
            ? StartPublishCommand.ExecuteAsync(null)
            : Task.CompletedTask;
    }

    private void InitializePublisherFlow()
    {
        PropertyChanged += (_, args) =>
        {
            switch (args.PropertyName)
            {
                case nameof(IsPublishPanelOpen):
                    if (IsPublishPanelOpen) SelectedAudio = AudioSources.FirstOrDefault(choice => choice.SourceId is null);
                    UpdatePickerPreviews();
                    break;
                case nameof(SelectedPublishSource):
                    // Changing capture scope always requires reviewing it again; audio is never inherited silently.
                    SelectedAudio = AudioSources.FirstOrDefault(choice => choice.SourceId is null);
                    UpdatePickerPreviews();
                    break;
            }

            if (args.PropertyName is nameof(Busy) or nameof(IsPublishPanelOpen) or nameof(SelectedPublishSource) or
                nameof(SelectedSourceAvailable) or nameof(CanStartPublish) or nameof(HasVoice) or nameof(SelectedAudio)
                or
                nameof(CanPublishCamera) or nameof(CanPublishScreen))
                ConfirmPublishCommand.NotifyCanExecuteChanged();
        };
    }

    private bool IsPickerPreviewRequested(PublishSourceChoice source)
    {
        return source.PreviewVisible ||
               IsPublishPanelOpen && ReferenceEquals(source,
                   SelectedPublishSource);
    }
}
