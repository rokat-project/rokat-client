using Avalonia.Controls;
using Rokat.Desktop.Views.Profile;

namespace Rokat.Desktop.Views.Onboarding;

/// <summary>Edits profile images at the same aspect ratios as the public card.</summary>
public sealed partial class ProfileSetupCard : UserControl
{
    public ProfileSetupCard()
    {
        InitializeComponent();
        this.AttachProfileCropEditors();
        BannerArea.SizeChanged += (_, args) =>
        {
            var height = args.NewSize.Width / 3;
            if (height > 0 && Math.Abs(BannerArea.Height - height) > .01) BannerArea.Height = height;
        };
    }
}
