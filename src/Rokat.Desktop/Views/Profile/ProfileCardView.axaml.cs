using Avalonia.Controls;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Services.Profiles;
using Rokat.Desktop.ViewModels.Profile;

namespace Rokat.Desktop.Views.Profile;

/// <summary>Hosts the shared profile card and reports its visibility for live updates.</summary>
public sealed partial class ProfileCardView : UserControl
{
    private ProfileCardViewModel? _model;

    public ProfileCardView()
    {
        InitializeComponent();
        ProfileBanner.SizeChanged += (_, args) =>
        {
            var height = args.NewSize.Width / 3;
            if (height > 0 && Math.Abs(ProfileBanner.Height - height) > .01) ProfileBanner.Height = height;
        };
        this.ObserveAttachedDataContext<ProfileCardViewModel>(ObserveModel);
        _ = new ProfileVisibilityObserver(this, UpdateModelVisibility);
        PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty) UpdateModelVisibility();
        };
    }

    private void ObserveModel(ProfileCardViewModel? model)
    {
        _model?.SetVisible(false);
        _model = model;
        UpdateModelVisibility();
    }

    private void UpdateModelVisibility() => _model?.SetVisible(IsVisible && IsEffectivelyVisible);
}
