using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Messaging;
using Lucide.Avalonia;
using Rokat.Desktop.Controls.Settings;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Renders a native, keyboard-accessible bot field without executable content or arbitrary resource requests.</summary>
public sealed class BotInputFieldView : UserControl
{
    public static readonly StyledProperty<BotInputFieldItem?> FieldProperty =
        AvaloniaProperty.Register<BotInputFieldView, BotInputFieldItem?>(nameof(Field));

    public BotInputFieldItem? Field
    {
        get => GetValue(FieldProperty);
        set => SetValue(FieldProperty, value);
    }

    private BotInputFieldItem? _observed;
    private readonly StackPanel _body = new() { Spacing = 4 };
    private bool _attached, _syncingChoices;
    private TextBlock? _error, _count, _selected, _loading, _empty;
    private Button? _more;
    private ListBox? _options;
    private StackPanel? _files;
    private string _query = string.Empty;

    public BotInputFieldView()
    {
        Content = _body;
        AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            Strings.CultureMessenger.Register<BotInputFieldView, Strings.CultureChangedMessage>(this,
                static (recipient, _) => recipient.Build());
            Observe();
            Build();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            Strings.CultureMessenger.Unregister<Strings.CultureChangedMessage>(this);
            Unobserve();
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (!(change.Property == FieldProperty && _attached)) return;

        Observe();
        Build();
    }

    private void Observe()
    {
        Unobserve();
        _observed = Field;
        if (_observed is null) return;
        _observed.PropertyChanged += OnFieldChanged;
        _observed.Choices.CollectionChanged += OnOptionsChanged;
        _observed.Files.CollectionChanged += OnFilesChanged;
    }

    private void Unobserve()
    {
        if (_observed is null) return;
        _observed.PropertyChanged -= OnFieldChanged;
        _observed.Choices.CollectionChanged -= OnOptionsChanged;
        _observed.Files.CollectionChanged -= OnFilesChanged;
        _observed = null;
    }

    private void OnFieldChanged(object? sender, PropertyChangedEventArgs args)
    {
        RefreshState();
    }

    private void OnOptionsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
    {
        BuildOptions();
    }

    private void OnFilesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
    {
        BuildFiles();
    }

    private static TextBlock Help(string text)
    {
        return new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Classes = { "settingsHelp" } };
    }

    private void Build()
    {
        _body.Children.Clear();
        _options = null;
        _files = null;
        _count = _selected = _loading = _empty = _error = null;
        _more = null;
        _query = string.Empty;
        if (Field is not { } field) return;
        if (field.Type != "boolean")
            _body.Children.Add(new TextBlock
            { Text = field.Label, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold });
        if (field.Description.Length > 0) _body.Children.Add(Help(field.Description));
        if (field.ConstraintText.Length > 0) _body.Children.Add(Help(field.ConstraintText));
        switch (field)
        {
            case { IsAttachment: true }:
                AddAttachmentPicker(field);
                break;
            case { IsChoice: true }:
                AddChoicePicker(field);
                break;
            case { Type: "boolean" }:
                AddCheckBox(field);
                break;
            case { Type: "datetime" }:
                AddDateTimePicker(field);
                break;
            default:
                AddTextInput(field);
                break;
        }

        _error = new TextBlock { Classes = { "errorMessage" }, TextWrapping = TextWrapping.Wrap };
        _body.Children.Add(_error);
        RefreshState();
    }

    private void AddAttachmentPicker(BotInputFieldItem field)
    {
        var pick = new Button
        {
            Content = Strings.Get("AttachFiles"),
            Classes = { "quiet" },
            HorizontalAlignment = HorizontalAlignment.Left
        };
        pick.Click += async (_, _) =>
        {
            if (!field.Enabled || TopLevel.GetTopLevel(this) is not { } top) return;
            var selected = await top.OpenFilePickerFromLocalFolderAsync(new FilePickerOpenOptions
            { AllowMultiple = field.MaximumValues > 1, Title = field.Label });
            try
            {
                if (!_attached || !ReferenceEquals(Field, field) || !field.Enabled) return;
                var paths = selected.Select(file => file.Path).ToArray();
                if (field.SelectFiles is { } select) await select(field, paths);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                field.SetError(Strings.Get("UiFilePickerFailed"));
            }
        };
        _body.Children.Add(pick);
        _files = new StackPanel { Spacing = 4 };
        _body.Children.Add(_files);
        BuildFiles();
    }

    private void AddChoicePicker(BotInputFieldItem field)
    {
        if (field.IsResource || field.Choices.Count > 7)
        {
            var search = new TextBox
            {
                PlaceholderText = Strings.Get("BotInputSearch"),
                MaxLength = BotSelectionQueryRequest.MaximumQueryLength
            };
            search.TextChanged += async (_, _) =>
            {
                _query = search.Text ?? string.Empty;
                if (field.IsResource) await field.SearchAsync(_query);
                else BuildOptions();
            };
            _body.Children.Add(search);
        }

        _count = Help(field.SelectionText);
        _count.IsVisible = field.MaximumValues > 1;
        _body.Children.Add(_count);
        _selected = Help(field.SelectedNames);
        _body.Children.Add(_selected);
        var clear = new Button
        {
            Content = Strings.Get("BotInputClearSelection"),
            Classes = { "quiet" },
            HorizontalAlignment = HorizontalAlignment.Left
        };
        clear.Click += (_, _) =>
        {
            field.ClearSelection();
            BuildOptions();
        };
        clear.IsVisible = field.MaximumValues > 1 || !field.Definition.Required;
        _body.Children.Add(clear);
        _options = new ListBox
        {
            MaxHeight = 180,
            SelectionMode = field.MaximumValues > 1
                ? SelectionMode.Multiple | SelectionMode.Toggle
                : SelectionMode.Single,
            Classes = { "botOptions" },
            ItemTemplate = new FuncDataTemplate<BotInputChoiceItem?>((choice, _) =>
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
                row.Children.Add(new LucideIcon
                {
                    Kind = field.MaximumValues > 1 ? LucideIconKind.Square : LucideIconKind.Circle,
                    Size = 16,
                    Classes = { "botChoiceUnselected" },
                    VerticalAlignment = VerticalAlignment.Center
                });
                row.Children.Add(new LucideIcon
                {
                    Kind = field.MaximumValues > 1 ? LucideIconKind.SquareCheck : LucideIconKind.CircleDot,
                    Size = 16,
                    Classes = { "botChoiceSelected" },
                    VerticalAlignment = VerticalAlignment.Center
                });
                var label = new TextBlock
                { Text = choice?.Label ?? string.Empty, TextWrapping = TextWrapping.Wrap };
                Grid.SetColumn(label, 1);
                row.Children.Add(label);
                return row;
            })
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_options, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(_options, ScrollBarVisibility.Hidden);
        _options.SelectionChanged += (_, args) =>
        {
            if (_syncingChoices) return;
            foreach (var choice in args.RemovedItems.OfType<BotInputChoiceItem>()) field.Select(choice, false);
            var rejected = false;
            foreach (var choice in args.AddedItems.OfType<BotInputChoiceItem>())
                if (!field.Select(choice, true))
                    rejected = true;
            if (rejected) SynchronizeSelection();
        };
        var optionsFrame = new Border
        {
            Child = _options,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4)
        };
        optionsFrame.Bind(Border.BackgroundProperty, optionsFrame.GetResourceObservable("RokatSurfaceBrush"));
        optionsFrame.Bind(Border.BorderBrushProperty, optionsFrame.GetResourceObservable("RokatBorderBrush"));
        optionsFrame.Bind(Border.CornerRadiusProperty, optionsFrame.GetResourceObservable("ControlCornerRadius"));
        _body.Children.Add(optionsFrame);
        _empty = Help(Strings.Get("BotInputNoOptions"));
        _body.Children.Add(_empty);
        _loading = Help(Strings.Get("BotInputLoading"));
        _body.Children.Add(_loading);
        _more = new Button
        {
            Content = Strings.Get("UiShowMore"),
            Classes = { "quiet" },
            HorizontalAlignment = HorizontalAlignment.Left
        };
        _more.Click += async (_, _) => await field.SearchAsync(_query, true);
        _body.Children.Add(_more);
        BuildOptions();
        if (field is { IsResource: true, Choices.Count: 0 }) _ = field.SearchAsync(string.Empty);
    }

    private void AddCheckBox(BotInputFieldItem field)
    {
        var input = new CheckBox
        {
            IsChecked = field.Checked,
            Content = new TextBlock { Text = field.Label, TextWrapping = TextWrapping.Wrap }
        };
        input.IsCheckedChanged += (_, _) => field.Checked = input.IsChecked == true;
        _body.Children.Add(input);
    }

    private void AddDateTimePicker(BotInputFieldItem field)
    {
        var date = new LocalizedDatePicker { DayFormat = "dd", MonthFormat = "MMM", YearFormat = "yyyy" };
        var time = new TimePicker { ClockIdentifier = "24HourClock" };
        time.Resources["StringTimePickerHourText"] = Strings.Get("BotInputHour");
        time.Resources["StringTimePickerMinuteText"] = Strings.Get("BotInputMinute");
        if (DateTimeOffset.TryParse(field.Text, System.Globalization.CultureInfo.CurrentCulture, System.Globalization.DateTimeStyles.None, out var initial))
        {
            date.SelectedDate = initial.ToLocalTime();
            time.SelectedTime = initial.ToLocalTime().TimeOfDay;
        }

        date.PropertyChanged += (_, args) =>
        {
            if (args.Property == DatePicker.SelectedDateProperty) UpdateDate();
        };
        time.PropertyChanged += (_, args) =>
        {
            if (args.Property == TimePicker.SelectedTimeProperty) UpdateDate();
        };
        var dateField = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 12, 8) };
        dateField.Children.Add(Help(Strings.Get("BotInputDate")));
        dateField.Children.Add(date);
        var timeField = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 8) };
        timeField.Children.Add(Help(Strings.Get("BotInputTime")));
        timeField.Children.Add(time);
        var dateTime = new WrapPanel { Orientation = Orientation.Horizontal };
        dateTime.Children.Add(dateField);
        dateTime.Children.Add(timeField);
        _body.Children.Add(dateTime);
        _body.Children.Add(Help(TimeZoneInfo.Local.DisplayName));
        return;

        void UpdateDate()
        {
            if (date.SelectedDate is not { } day || time.SelectedTime is not { } clock)
            {
                field.Text = string.Empty;
                return;
            }

            var local = DateTime.SpecifyKind(day.Date + clock, DateTimeKind.Unspecified);
            if (TimeZoneInfo.Local.IsInvalidTime(local))
            {
                field.Text = "invalid";
                return;
            }

            field.Text = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToUniversalTime()
                .ToString("O");
        }
    }

    private void AddTextInput(BotInputFieldItem field)
    {
        var input = new TextBox
        {
            Text = field.Text,
            PlaceholderText = field.Placeholder,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = field.Type == "multiline",
            MaxLength = field.Definition.MaxLength ?? 4000,
            MaxHeight = 180
        };
        input.TextChanged += (_, _) => field.Text = input.Text ?? string.Empty;
        _body.Children.Add(input);
    }

    private void BuildOptions()
    {
        if (_options is null || Field is not { } field) return;
        _syncingChoices = true;
        try
        {
            // Filtering and pagination change visibility only; the field owns the full selection.
            _options.ItemsSource = field.Choices.Where(choice => field.IsResource ||
                                                                 choice.Label.Contains(_query,
                                                                     StringComparison.CurrentCultureIgnoreCase))
                .ToArray();
        }
        finally
        {
            _syncingChoices = false;
        }

        SynchronizeSelection();
        RefreshState();
    }

    private void SynchronizeSelection()
    {
        if (_options is null || Field is not { } field) return;
        _syncingChoices = true;
        try
        {
            _options.SelectedItems?.Clear();
            foreach (var choice in _options.Items.OfType<BotInputChoiceItem>().Where(field.IsSelected))
                _options.SelectedItems?.Add(choice);
        }
        finally
        {
            _syncingChoices = false;
        }
    }

    private void BuildFiles()
    {
        if (_files is null || Field is not { } field) return;
        _files.Children.Clear();
        foreach (var file in field.Files)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            row.Children.Add(Help(file.FileName));
            var remove = new Button { Content = Strings.Get("UiRemoveFile"), Classes = { "quiet" } };
            remove.Click += (_, _) =>
            {
                if (field.Enabled) field.Files.Remove(file);
            };
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);
            _files.Children.Add(row);
        }
    }

    private void RefreshState()
    {
        if (Field is not { } field) return;
        _body.IsEnabled = field.Enabled;
        _count?.Text = field.SelectionText;
        if (_selected is not null)
        {
            _selected.Text = field.SelectedNames;
            _selected.IsVisible = field is { MaximumValues: > 1, SelectedNames.Length: > 0 };
        }

        _loading?.IsVisible = field.Loading;
        if (_empty is not null)
        {
            _empty.Text = Strings.Get(string.IsNullOrWhiteSpace(_query) ? "BotInputNoOptions" : "BotNoMatchingOptions");
            _empty.IsVisible = !field.Loading && _options?.Items.Count == 0 && field.Error.Length == 0;
        }
        if (_more is not null)
        {
            _more.IsVisible = field.HasMore;
            _more.IsEnabled = !field.Loading;
        }

        if (_error is null) return;

        _error.Text = field.Error;
        _error.IsVisible = field.Error.Length > 0;
    }
}
