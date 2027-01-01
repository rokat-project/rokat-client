using Avalonia.Controls;
using Avalonia.Interactivity;
using Lucide.Avalonia;
using Rokat.Desktop.Localization;
using Rokat.Desktop.ViewModels.Shell;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Updates the participant ban menu entry using the active rules accessible to this moderator.</summary>
public sealed partial class MainWindow
{
    private MenuItem CreateMemberBanItem(ContextMenu menu, MainWindowViewModel model, Guid userId,
        string label, bool availableToEveryone, Func<bool>? isCurrentRow, Func<Task> openBanEditor)
    {
        var context = model.ActiveContext;
        IReadOnlyList<BanDto> activeBans = [];
        var item = AdminItem(label, LucideIconKind.Ban, availableToEveryone, () => activeBans.Count switch
        {
            0 => IsCurrent() ? openBanEditor() : Task.CompletedTask,
            1 => RevokeAsync(activeBans[0].Id),
            _ => Task.CompletedTask
        });
        if (!model.CanRevokeMemberBans || context?.UserId == userId) return item;

        if (menu.IsOpen) _ = LoadAsync();
        else menu.Opened += OnMenuOpened;
        return item;

        void OnMenuOpened(object? sender, RoutedEventArgs args)
        {
            menu.Opened -= OnMenuOpened;
            _ = LoadAsync();
        }

        async Task LoadAsync()
        {
            using var loading = new CancellationTokenSource();
            menu.Closed += OnMenuClosed;
            item.IsEnabled = false;
            try
            {
                var bans = await model.ReadActiveMemberBansAsync(userId, loading.Token);
                if (!menu.IsOpen || !ReferenceEquals(_pointerMenu, menu) || !IsCurrent()) return;
                if (bans is null)
                {
                    ToolTip.SetTip(item, Strings.Get("MemberModerationFailed"));
                    return;
                }

                activeBans = bans;
                item.IsEnabled = true;
                if (activeBans.Count == 0) return;
                item.Header = Strings.Get("AdminRevokeBan");
                item.Icon = MenuIcon(LucideIconKind.ShieldOff);
                item.Classes.Set("adminAction", !AdministrationAccessPolicy.CanOpen("bans",
                    model.EveryoneServerPermissions));
                if (activeBans.Count == 1) return;

                foreach (var ban in activeBans)
                {
                    var description = ban.ExpiresAt is { } expires
                        ? expires.ToLocalTime().ToString("g", Strings.Culture)
                        : Strings.Get("UiPermanent");
                    var rule = new MenuItem { Header = $"{description} · {ban.Id.ToString("N")[..8]}" };
                    var evidence = string.Format(Strings.Culture, Strings.Get("AdminBanEvidence"),
                        ban.IpAddressCount, ban.Devices.Count);
                    ToolTip.SetTip(rule, string.IsNullOrWhiteSpace(ban.Reason)
                        ? evidence
                        : $"{ban.Reason}{Environment.NewLine}{evidence}");
                    rule.Click += async (_, args) =>
                    {
                        args.Handled = true;
                        await RevokeAsync(ban.Id);
                    };
                    item.Items.Add(rule);
                }
            }
            finally
            {
                menu.Closed -= OnMenuClosed;
            }

            return;

            void OnMenuClosed(object? sender, RoutedEventArgs args) => loading.Cancel();
        }

        bool IsCurrent() => ReferenceEquals(_viewModel, model) && ReferenceEquals(model.ActiveContext, context) &&
                            isCurrentRow?.Invoke() != false;

        Task RevokeAsync(Guid id) => IsCurrent() ? model.RevokeMemberBanAsync(id) : Task.CompletedTask;
    }
}
