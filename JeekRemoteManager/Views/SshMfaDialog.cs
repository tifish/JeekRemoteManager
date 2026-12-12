using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekRemoteManager.Models;
using JeekRemoteManager.Services;

namespace JeekRemoteManager.Views;

internal static class SshMfaDialog
{
    internal const string CurrentCodeElementName = "SshMfaCurrentCode";
    internal const string SharedCountdownPillElementName = "SshMfaSharedCountdownPill";
    internal const string SharedRemainingElementName = "SshMfaSharedRemaining";
    internal const string SharedCountdownRingElementName = "SshMfaSharedCountdownRing";
    internal const string RowNameElementName = "SshMfaRowName";
    internal const string RowSubtitleElementName = "SshMfaRowSubtitle";
    internal const string RowFeedbackElementName = "SshMfaRowFeedback";
    internal const string RowRemainingElementName = "SshMfaRowRemaining";
    internal const string RowCountdownRingElementName = "SshMfaRowCountdownRing";
    internal const string RowCopyButtonElementName = "SshMfaRowCopyButton";
    internal const string RowEditButtonElementName = "SshMfaRowEditButton";
    internal const string RowRemoveButtonElementName = "SshMfaRowRemoveButton";

    private const long FeedbackDurationMs = 2_500;

    internal sealed class MfaProfileEntry : INotifyPropertyChanged
    {
        private string _displayCode = "—";
        private string _remainingText = "";
        private double _progress;
        private bool _isAvailable;
        private bool _isExpiringSoon;
        private bool _showPerRowCountdown;
        private bool _isCopying;
        private string? _feedbackText;
        private bool _isFeedbackError;

        internal MfaProfileEntry(SshMfaProfileStore.Profile profile)
        {
            Id = profile.Id;
            Name = profile.Name;
            Choice = new SshMfaProfileChoice(profile.Id, profile.Name);
            InputSummary = FormatInputSummary(profile.Input);
            SearchCorpus = string.IsNullOrWhiteSpace(profile.Input?.Prompt)
                ? profile.Name
                : $"{profile.Name}\n{profile.Input.Prompt}";
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        internal Guid Id { get; }
        internal string Name { get; }
        internal SshMfaProfileChoice Choice { get; }
        internal string InputSummary { get; }
        internal string SearchCorpus { get; }
        internal (long ValidFrom, long ExpiresAt)? DisplayedWindow { get; private set; }
        internal long? LastShownRemainingSeconds { get; private set; }
        internal long? FeedbackClearAtTickMs { get; private set; }

        internal string DisplayCode
        {
            get => _displayCode;
            private set => SetField(ref _displayCode, value);
        }

        internal string RemainingText
        {
            get => _remainingText;
            private set => SetField(ref _remainingText, value);
        }

        internal double Progress
        {
            get => _progress;
            private set => SetField(ref _progress, value);
        }

        internal bool IsAvailable
        {
            get => _isAvailable;
            private set
            {
                if (SetField(ref _isAvailable, value))
                    OnPropertyChanged(nameof(CanCopy));
            }
        }

        internal bool IsExpiringSoon
        {
            get => _isExpiringSoon;
            private set => SetField(ref _isExpiringSoon, value);
        }

        internal bool ShowPerRowCountdown
        {
            get => _showPerRowCountdown;
            set => SetField(ref _showPerRowCountdown, value);
        }

        internal long? PeriodSeconds => DisplayedWindow is { } window
            ? Math.Max(1L, window.ExpiresAt - window.ValidFrom)
            : null;

        internal bool IsCopying
        {
            get => _isCopying;
            set
            {
                if (SetField(ref _isCopying, value))
                    OnPropertyChanged(nameof(CanCopy));
            }
        }

        internal bool CanCopy => _isAvailable && !_isCopying;

        internal string? FeedbackText
        {
            get => _feedbackText;
            private set
            {
                if (SetField(ref _feedbackText, value))
                {
                    OnPropertyChanged(nameof(HasFeedback));
                    OnPropertyChanged(nameof(JustCopied));
                }
            }
        }

        internal bool IsFeedbackError
        {
            get => _isFeedbackError;
            private set
            {
                if (SetField(ref _isFeedbackError, value))
                    OnPropertyChanged(nameof(JustCopied));
            }
        }

        internal bool HasFeedback => !string.IsNullOrEmpty(_feedbackText);
        internal bool JustCopied => HasFeedback && !_isFeedbackError;

        internal void ApplyCode(SshTotp.TimedCode? code, DateTimeOffset now)
        {
            DisplayedWindow = code is null ? null : (code.ValidFrom, code.ExpiresAt);
            LastShownRemainingSeconds = null;
            if (code is null)
            {
                DisplayCode = "—";
                RemainingText = Localizer.Get("SshMfaCodeUnavailable");
                Progress = 0;
                IsAvailable = false;
                IsExpiringSoon = false;
                return;
            }

            DisplayCode = SshTotp.FormatDisplayCode(code.Value);
            IsAvailable = true;
            UpdateCountdown(now);
        }

        internal void UpdateCountdown(DateTimeOffset now)
        {
            if (DisplayedWindow is not { } window)
                return;

            var period = Math.Max(1L, window.ExpiresAt - window.ValidFrom);
            var remainingSeconds = Math.Max(0L, window.ExpiresAt - now.ToUnixTimeSeconds());
            if (LastShownRemainingSeconds != remainingSeconds)
            {
                LastShownRemainingSeconds = remainingSeconds;
                RemainingText = string.Format(Localizer.Get("SshMfaCodeRemaining"), remainingSeconds);
            }

            var remainingMs = window.ExpiresAt * 1000.0 - now.ToUnixTimeMilliseconds();
            Progress = Math.Clamp(remainingMs / (period * 1000.0), 0.0, 1.0);
            var warningThreshold = Math.Min(5L, Math.Max(1L, period / 4));
            IsExpiringSoon = remainingSeconds <= warningThreshold;
        }

        internal void ShowFeedback(string localizationKey, bool isError)
        {
            IsFeedbackError = isError;
            FeedbackText = Localizer.Get(localizationKey);
            FeedbackClearAtTickMs = Environment.TickCount64 + FeedbackDurationMs;
        }

        internal void ClearFeedback()
        {
            FeedbackClearAtTickMs = null;
            IsFeedbackError = false;
            FeedbackText = null;
        }

        internal void ExpireFeedbackIfDue(long nowTickMs)
        {
            if (FeedbackClearAtTickMs is { } clearAt && nowTickMs >= clearAt)
                ClearFeedback();
        }

        internal void ClearCode()
        {
            DisplayedWindow = null;
            LastShownRemainingSeconds = null;
            FeedbackClearAtTickMs = null;
            DisplayCode = "";
            RemainingText = "";
            Progress = 0;
            IsAvailable = false;
            IsExpiringSoon = false;
            IsCopying = false;
            IsFeedbackError = false;
            FeedbackText = null;
        }

        private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return false;
            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        private static string FormatInputSummary(SshMfaInput? input)
        {
            var mode = input?.Mode ?? SshMfaInputMode.SshAuthentication;
            return mode switch
            {
                SshMfaInputMode.MatchPrompt when !string.IsNullOrWhiteSpace(input?.Prompt) =>
                    string.Format(Localizer.Get("SshMfaInputMatchPromptSummary"), input.Prompt.Trim()),
                SshMfaInputMode.MatchPrompt => Localizer.Get("SshMfaInputMatchPrompt"),
                SshMfaInputMode.OnShellOpen => Localizer.Get("SshMfaInputOnShellOpen"),
                _ => Localizer.Get("SshMfaInputAuthentication"),
            };
        }
    }

    private sealed class CountdownRing : Control
    {
        public static readonly StyledProperty<double> ProgressProperty =
            AvaloniaProperty.Register<CountdownRing, double>(nameof(Progress), 1.0);
        public static readonly StyledProperty<IBrush?> TrackBrushProperty =
            AvaloniaProperty.Register<CountdownRing, IBrush?>(nameof(TrackBrush));
        public static readonly StyledProperty<IBrush?> FillBrushProperty =
            AvaloniaProperty.Register<CountdownRing, IBrush?>(nameof(FillBrush));
        public static readonly StyledProperty<double> StrokeThicknessProperty =
            AvaloniaProperty.Register<CountdownRing, double>(nameof(StrokeThickness), 2.0);

        static CountdownRing()
        {
            AffectsRender<CountdownRing>(ProgressProperty, TrackBrushProperty, FillBrushProperty, StrokeThicknessProperty);
        }

        public double Progress
        {
            get => GetValue(ProgressProperty);
            set => SetValue(ProgressProperty, value);
        }

        public IBrush? TrackBrush
        {
            get => GetValue(TrackBrushProperty);
            set => SetValue(TrackBrushProperty, value);
        }

        public IBrush? FillBrush
        {
            get => GetValue(FillBrushProperty);
            set => SetValue(FillBrushProperty, value);
        }

        public double StrokeThickness
        {
            get => GetValue(StrokeThicknessProperty);
            set => SetValue(StrokeThicknessProperty, value);
        }

        private Pen? _cachedTrackPen;
        private IBrush? _cachedTrackBrush;
        private double _cachedTrackStroke;
        private Pen? _cachedFillPen;
        private IBrush? _cachedFillBrush;
        private double _cachedFillStroke;

        public override void Render(DrawingContext context)
        {
            var size = Math.Min(Bounds.Width, Bounds.Height);
            var stroke = StrokeThickness;
            if (size <= stroke)
                return;

            var center = new Point(Bounds.Width / 2.0, Bounds.Height / 2.0);
            var radius = (size - stroke) / 2.0;

            if (TrackBrush is { } track)
            {
                if (_cachedTrackPen is null || !ReferenceEquals(_cachedTrackBrush, track) || _cachedTrackStroke != stroke)
                {
                    _cachedTrackBrush = track;
                    _cachedTrackStroke = stroke;
                    _cachedTrackPen = new Pen(track, stroke);
                }
                context.DrawEllipse(null, _cachedTrackPen, center, radius, radius);
            }

            var progress = Math.Clamp(Progress, 0.0, 1.0);
            if (FillBrush is not { } fill || progress <= 0.001)
                return;

            if (_cachedFillPen is null || !ReferenceEquals(_cachedFillBrush, fill) || _cachedFillStroke != stroke)
            {
                _cachedFillBrush = fill;
                _cachedFillStroke = stroke;
                _cachedFillPen = new Pen(fill, stroke, lineCap: PenLineCap.Round);
            }
            var pen = _cachedFillPen;
            if (progress >= 0.999)
            {
                context.DrawEllipse(null, pen, center, radius, radius);
                return;
            }

            const double startRadians = -Math.PI / 2.0;
            var sweepDegrees = progress * 360.0;
            var endRadians = startRadians + progress * Math.PI * 2.0;
            var startPoint = new Point(center.X, center.Y - radius);
            var endPoint = new Point(
                center.X + radius * Math.Cos(endRadians),
                center.Y + radius * Math.Sin(endRadians));

            var geometry = new StreamGeometry();
            using (var gc = geometry.Open())
            {
                gc.BeginFigure(startPoint, isFilled: false);
                gc.ArcTo(endPoint, new Size(radius, radius), 0.0, sweepDegrees > 180.0, SweepDirection.Clockwise);
                gc.EndFigure(isClosed: false);
            }

            context.DrawGeometry(null, pen, geometry);
        }
    }

    internal static Task ShowManagerAsync(Window owner, SshMfaProfileStore store,
        Func<Window, string, string, Task<bool>> confirm, TimeProvider? clock = null,
        Func<string, Task>? writeClipboard = null)
    {
        clock ??= TimeProvider.System;
        var allEntries = new List<MfaProfileEntry>();
        var visibleEntries = new List<MfaProfileEntry>();

        var clearSearch = new Button
        {
            Name = "SshMfaSearchClearButton",
            Classes = { "toolbar", "field-inline-action" },
            Margin = new Thickness(0, 0, 4, 0),
            IsVisible = false,
            Content = CreateIcon("\uE711", 10),
        };
        ToolTip.SetTip(clearSearch, Localizer.Get("SshMfaSearchClear"));

        var searchIcon = CreateIcon("\uE721", 12);
        searchIcon.Margin = new Thickness(8, 0, 0, 0);
        searchIcon[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextMutedBrush");

        var searchBox = new TextBox
        {
            Name = "SshMfaSearchBox",
            PlaceholderText = Localizer.Get("SshMfaSearchPlaceholder"),
            InnerLeftContent = searchIcon,
            InnerRightContent = clearSearch,
        };

        var sharedCountdownRing = new CountdownRing
        {
            Name = SharedCountdownRingElementName,
            Width = 14,
            Height = 14,
            StrokeThickness = 2.0,
            VerticalAlignment = VerticalAlignment.Center,
        };
        sharedCountdownRing[!CountdownRing.TrackBrushProperty] = new DynamicResourceExtension("BorderBrushSoft");
        sharedCountdownRing[!CountdownRing.FillBrushProperty] = new DynamicResourceExtension("AccentBrush");

        var sharedRemainingText = new TextBlock
        {
            Name = SharedRemainingElementName,
            Classes = { "mfa-countdown" },
            VerticalAlignment = VerticalAlignment.Center,
        };

        var sharedCountdownPill = new Border
        {
            Name = SharedCountdownPillElementName,
            Classes = { "mfa-shared-countdown" },
            IsVisible = false,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { sharedCountdownRing, sharedRemainingText },
            },
        };

        var add = new Button
        {
            Name = "SshMfaAddButton",
            Classes = { "accent" },
            Content = CreateIconLabel("\uE710", Localizer.Get("SshMfaAdd"), 12),
        };

        var headerBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 10,
            Children = { searchBox, sharedCountdownPill, add },
        };
        Grid.SetColumn(sharedCountdownPill, 1);
        Grid.SetColumn(add, 2);

        var error = CreateError();
        var summaryText = new TextBlock
        {
            Name = "SshMfaSummaryText",
            Classes = { "hint" },
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var close = new Button
        {
            Name = "SshMfaCloseButton",
            Content = Localizer.Get("Close"),
            MinWidth = 88,
            IsCancel = true,
        };

        var managerFooter = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            Children = { summaryText, close },
        };
        Grid.SetColumn(close, 1);

        var emptyAddButton = new Button
        {
            Name = "SshMfaEmptyAddButton",
            Classes = { "accent" },
            HorizontalAlignment = HorizontalAlignment.Center,
            Content = CreateIconLabel("\uE710", Localizer.Get("SshMfaAdd"), 12),
        };
        var emptyIcon = CreateIcon("\uE72E", 18);
        emptyIcon[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AccentBrush");
        var emptyState = new Border
        {
            Name = "SshMfaEmptyState",
            Classes = { "form-card" },
            IsVisible = false,
            Child = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 360,
                Spacing = 10,
                Children =
                {
                    new Border
                    {
                        Classes = { "icon-tile" },
                        Width = 44,
                        Height = 44,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Child = emptyIcon,
                    },
                    new TextBlock
                    {
                        Text = Localizer.Get("SshMfaEmptyTitle"),
                        Classes = { "section-title" },
                        HorizontalAlignment = HorizontalAlignment.Center,
                        TextAlignment = TextAlignment.Center,
                    },
                    new TextBlock
                    {
                        Text = Localizer.Get("SshMfaEmptyHint"),
                        Classes = { "hint" },
                        HorizontalAlignment = HorizontalAlignment.Center,
                        TextAlignment = TextAlignment.Center,
                    },
                    emptyAddButton,
                },
            },
        };

        var resetSearchButton = new Button
        {
            Name = "SshMfaNoMatchesClearButton",
            HorizontalAlignment = HorizontalAlignment.Center,
            Content = Localizer.Get("SshMfaSearchClear"),
        };
        var noMatchesState = new Border
        {
            Name = "SshMfaNoMatchesState",
            Classes = { "form-card" },
            IsVisible = false,
            Child = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 10,
                Children =
                {
                    new TextBlock
                    {
                        Text = Localizer.Get("SshMfaNoMatches"),
                        Classes = { "hint" },
                        HorizontalAlignment = HorizontalAlignment.Center,
                        TextAlignment = TextAlignment.Center,
                    },
                    resetSearchButton,
                },
            },
        };

        ListBox list = null!;
        Grid rootLayout = null!;
        Window manager = null!;
        var isAutoSizingHeight = false;
        var userResizedHeight = false;
        var isClosed = false;

        SshTotp.TimedCode? ReadCode(Guid id, string? fallbackEncrypted = null) =>
            SshTotp.ReadCurrentCode(store.TryGetEncryptedCredential(id) ?? fallbackEncrypted, clock);

        long? sharedPeriodSeconds = null;
        long? lastSharedRemainingSeconds = null;
        var lastSharedExpiring = false;

        void UpdateSharedCountdown(DateTimeOffset now)
        {
            if (sharedPeriodSeconds is not { } period || error.IsVisible)
            {
                sharedCountdownPill.IsVisible = false;
                return;
            }

            sharedCountdownPill.IsVisible = true;
            var nowSeconds = now.ToUnixTimeSeconds();
            var start = nowSeconds / period * period;
            var expiresAt = start + period;
            var remainingSeconds = Math.Max(0L, expiresAt - nowSeconds);
            if (lastSharedRemainingSeconds != remainingSeconds)
            {
                lastSharedRemainingSeconds = remainingSeconds;
                sharedRemainingText.Text = string.Format(Localizer.Get("SshMfaCodeRemaining"), remainingSeconds);
            }

            var remainingMs = expiresAt * 1000.0 - now.ToUnixTimeMilliseconds();
            sharedCountdownRing.Progress = Math.Clamp(remainingMs / (period * 1000.0), 0.0, 1.0);
            var warningThreshold = Math.Min(5L, Math.Max(1L, period / 4));
            var expiring = remainingSeconds <= warningThreshold;
            sharedCountdownPill.Classes.Set("expiring", expiring);
            sharedRemainingText.Classes.Set("expiring", expiring);
            if (lastSharedExpiring != expiring)
            {
                lastSharedExpiring = expiring;
                sharedCountdownRing[!CountdownRing.FillBrushProperty] =
                    new DynamicResourceExtension(expiring ? "WarningBrush" : "AccentBrush");
            }
        }

        void SyncCountdownMode(DateTimeOffset now)
        {
            long? firstPeriod = null;
            var hasMixed = false;
            foreach (var entry in allEntries)
            {
                if (entry.PeriodSeconds is not { } period)
                    continue;
                if (firstPeriod is null)
                    firstPeriod = period;
                else if (firstPeriod.Value != period)
                {
                    hasMixed = true;
                    break;
                }
            }

            sharedPeriodSeconds = !error.IsVisible && !hasMixed ? firstPeriod : null;
            lastSharedRemainingSeconds = null;
            foreach (var entry in allEntries)
                entry.ShowPerRowCountdown = hasMixed;

            UpdateSharedCountdown(now);
        }

        async Task CopyEntryCodeAsync(MfaProfileEntry entry)
        {
            if (entry.IsCopying)
                return;

            list.SelectedItem = entry;
            var now = clock.GetUtcNow();
            var code = ReadCode(entry.Id);
            entry.IsCopying = true;
            entry.ApplyCode(code, now);
            SyncCountdownMode(now);
            foreach (var other in allEntries)
                other.ClearFeedback();

            string? feedbackKey = null;
            var feedbackError = false;
            try
            {
                if (code is null)
                    return;
                if (writeClipboard is not null)
                    await writeClipboard(code.Value);
                else if (manager.Clipboard is { } clipboard)
                    await clipboard.SetTextAsync(code.Value);
                else
                    throw new InvalidOperationException("Clipboard is unavailable.");

                feedbackKey = "SshMfaCodeCopied";
            }
            catch (Exception ex) when (ex is InvalidOperationException or COMException or TimeoutException)
            {
                feedbackKey = "SshMfaCodeCopyFailed";
                feedbackError = true;
            }
            finally
            {
                entry.IsCopying = false;
                if (feedbackKey is not null && code is not null && manager.IsVisible
                    && entry.DisplayedWindow == (code.ValidFrom, code.ExpiresAt))
                {
                    entry.ShowFeedback(feedbackKey, feedbackError);
                }
            }
        }

        async Task EditAsync(SshMfaProfileChoice? profile)
        {
            var id = await CreateEditor(store, profile).ShowDialog<Guid?>(manager);
            if (!id.HasValue || isClosed)
                return;

            if (profile is null && !string.IsNullOrWhiteSpace(searchBox.Text))
            {
                var created = store.TryGetProfile(id.Value);
                if (created is not null && !MatchesSearch(created.Name, created.Input?.Prompt, searchBox.Text))
                    searchBox.Text = "";
            }

            Reload(id);
        }

        async Task RemoveAsync(MfaProfileEntry entry)
        {
            list.SelectedItem = entry;
            if (!await confirm(manager, Localizer.Get("DialogDeleteTitle"),
                string.Format(Localizer.Get("SshMfaRemovePrompt"), entry.Name)) || isClosed)
            {
                return;
            }

            try
            {
                store.Remove(entry.Id);
                Reload();
            }
            catch (Exception ex) when (IsStoreError(ex))
            {
                ShowError(error, "SshMfaStoreError");
            }
        }

        list = new ListBox
        {
            Name = "SshMfaProfileList",
            Classes = { "mfa-profile-list" },
            ItemTemplate = new FuncDataTemplate<MfaProfileEntry>((entry, _) =>
            {
                if (entry is null)
                    return new Border();

                var nameText = new TextBlock
                {
                    Name = RowNameElementName,
                    Text = entry.Name,
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                ToolTip.SetTip(nameText, entry.Name);

                var subtitleText = new TextBlock
                {
                    Name = RowSubtitleElementName,
                    Text = entry.InputSummary,
                    Classes = { "hint" },
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                ToolTip.SetTip(subtitleText, entry.InputSummary);

                var feedbackText = new TextBlock
                {
                    Name = RowFeedbackElementName,
                    Classes = { "mfa-feedback" },
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    IsVisible = false,
                };

                var subtitleSlot = new Grid
                {
                    Children = { subtitleText, feedbackText },
                };

                var identityColumn = new StackPanel
                {
                    Spacing = 3,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { nameText, subtitleSlot },
                };

                var codeText = new TextBlock
                {
                    Name = CurrentCodeElementName,
                    Classes = { "mfa-code" },
                    HorizontalAlignment = HorizontalAlignment.Left,
                };

                var countdownRing = new CountdownRing
                {
                    Name = RowCountdownRingElementName,
                    Width = 14,
                    Height = 14,
                    StrokeThickness = 2.0,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                countdownRing[!CountdownRing.TrackBrushProperty] = new DynamicResourceExtension("BorderBrushSoft");
                countdownRing[!CountdownRing.FillBrushProperty] = new DynamicResourceExtension("AccentBrush");

                var remainingText = new TextBlock
                {
                    Name = RowRemainingElementName,
                    Classes = { "mfa-countdown" },
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };

                var countdownRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { countdownRing, remainingText },
                };

                var codeColumn = new StackPanel
                {
                    Spacing = 3,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { codeText, countdownRow },
                };

                var copyIcon = CreateIcon("\uE8C8", 12);
                var copyLabel = new TextBlock
                {
                    Text = Localizer.Get("Copy"),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var copyButton = new Button
                {
                    Name = RowCopyButtonElementName,
                    Classes = { "mfa-row-copy" },
                    MinWidth = 84,
                    Padding = new Thickness(10, 4),
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children = { copyIcon, copyLabel },
                    },
                };
                copyButton.Click += async (_, _) =>
                {
                    try { await CopyEntryCodeAsync(entry); }
                    catch { ShowError(error, "SshMfaStoreError"); }
                };

                var editButton = new Button
                {
                    Name = RowEditButtonElementName,
                    MinWidth = 76,
                    Padding = new Thickness(10, 4),
                    Content = CreateIconLabel("\uE70F", Localizer.Get("Edit"), 12),
                };
                editButton.Click += async (_, _) =>
                {
                    try
                    {
                        list.SelectedItem = entry;
                        await EditAsync(entry.Choice);
                    }
                    catch
                    {
                        ShowError(error, "SshMfaStoreError");
                    }
                };

                var removeIcon = new TextBlock
                {
                    Classes = { "toolbar-action-icon", "danger" },
                    Text = "\uE74D",
                };
                var removeButton = new Button
                {
                    Name = RowRemoveButtonElementName,
                    Classes = { "toolbar", "icon-button", "mfa-row-remove" },
                    Content = removeIcon,
                };
                ToolTip.SetTip(removeButton, Localizer.Get("SshMfaRemove"));
                removeButton.Click += async (_, _) =>
                {
                    try { await RemoveAsync(entry); }
                    catch { ShowError(error, "SshMfaStoreError"); }
                };

                var actionsColumn = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { copyButton, editButton, removeButton },
                };

                var rowGrid = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,156,Auto"),
                    ColumnSpacing = 14,
                    Children = { identityColumn, codeColumn, actionsColumn },
                };
                Grid.SetColumn(codeColumn, 1);
                Grid.SetColumn(actionsColumn, 2);

                var card = new Border
                {
                    Classes = { "mfa-profile-card" },
                    Child = rowGrid,
                };

                var lastExpiring = false;
                void Sync()
                {
                    codeText.Text = entry.DisplayCode;
                    codeText.Classes.Set("expiring", entry.IsAvailable && entry.IsExpiringSoon);
                    codeText.Classes.Set("unavailable", !entry.IsAvailable);

                    var showCountdownRow = !entry.IsAvailable || entry.ShowPerRowCountdown;
                    countdownRow.IsVisible = showCountdownRow;
                    remainingText.Text = entry.RemainingText;
                    remainingText.Classes.Set("expiring", entry.IsAvailable && entry.IsExpiringSoon);
                    remainingText.Classes.Set("unavailable", !entry.IsAvailable);
                    ToolTip.SetTip(remainingText, entry.IsAvailable ? null : entry.RemainingText);

                    countdownRing.IsVisible = entry.IsAvailable && entry.ShowPerRowCountdown;
                    countdownRing.Progress = entry.Progress;
                    if (lastExpiring != entry.IsExpiringSoon)
                    {
                        lastExpiring = entry.IsExpiringSoon;
                        countdownRing[!CountdownRing.FillBrushProperty] =
                            new DynamicResourceExtension(entry.IsExpiringSoon ? "WarningBrush" : "AccentBrush");
                    }

                    copyButton.IsEnabled = entry.CanCopy;
                    copyButton.Classes.Set("copied", entry.JustCopied);
                    copyIcon.Text = entry.JustCopied ? "\uE73E" : "\uE8C8";
                    copyLabel.Text = Localizer.Get(entry.JustCopied ? "SshMfaCopiedShort" : "Copy");

                    subtitleText.IsVisible = !entry.HasFeedback;
                    feedbackText.IsVisible = entry.HasFeedback;
                    feedbackText.Text = entry.FeedbackText ?? "";
                    feedbackText.Classes.Set("error", entry.IsFeedbackError);
                }

                void OnEntryChanged(object? _, PropertyChangedEventArgs e)
                {
                    // Progress ticks at 5 Hz; update only the visible ring instead of re-syncing the whole row.
                    if (e.PropertyName == nameof(MfaProfileEntry.Progress))
                    {
                        if (entry.IsAvailable && entry.ShowPerRowCountdown)
                            countdownRing.Progress = entry.Progress;
                        return;
                    }

                    Sync();
                }

                var subscribed = false;
                void Subscribe()
                {
                    if (subscribed)
                        return;
                    subscribed = true;
                    entry.PropertyChanged += OnEntryChanged;
                    Sync();
                }

                void Unsubscribe()
                {
                    if (!subscribed)
                        return;
                    subscribed = false;
                    entry.PropertyChanged -= OnEntryChanged;
                    codeText.Text = "";
                }

                Subscribe();
                card.AttachedToVisualTree += (_, _) => Subscribe();
                card.DetachedFromVisualTree += (_, _) => Unsubscribe();
                return card;
            }),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);

        var bodyHost = new Grid
        {
            Children = { list, emptyState, noMatchesState },
        };

        rootLayout = new Grid
        {
            Margin = new Thickness(20),
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"),
            RowSpacing = 12,
            Children = { headerBar, bodyHost, error, managerFooter },
        };
        Grid.SetRow(bodyHost, 1);
        Grid.SetRow(error, 2);
        Grid.SetRow(managerFooter, 3);

        const double managerMinHeight = 232;
        const double managerMaxAutoHeight = 580;
        const double managerEstimatedChromeHeight = 140;
        const double managerEmptyBodyHeight = 206;
        const double managerCompactRowHeight = 68;
        const double managerTallRowHeight = 78;

        manager = new Window
        {
            Title = Localizer.Get("SshMfaManagerTitle"),
            Width = 680,
            Height = managerMinHeight,
            MinWidth = 580,
            MinHeight = managerMinHeight,
            CanResize = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = rootLayout,
        };

        double MaxAutoHeight()
        {
            if (isClosed)
                return managerMaxAutoHeight;

            var hostWindow = manager.IsVisible ? manager : owner;
            Avalonia.Platform.Screen? screen = null;
            try
            {
                screen = hostWindow.IsVisible ? hostWindow.Screens?.ScreenFromWindow(hostWindow) : null;
            }
            catch (ObjectDisposedException)
            {
                return managerMaxAutoHeight;
            }
            if (screen is null || screen.Scaling <= 0)
                return managerMaxAutoHeight;
            var workHeight = screen.WorkingArea.Height / screen.Scaling;
            return Math.Max(managerMinHeight, Math.Min(managerMaxAutoHeight, Math.Floor(workHeight * 0.82)));
        }

        void SetAutoHeight(double targetHeight)
        {
            if (isClosed)
                return;

            var clamped = Math.Clamp(Math.Ceiling(targetHeight), managerMinHeight, MaxAutoHeight());
            if (Math.Abs(manager.Height - clamped) < 1.0)
                return;

            isAutoSizingHeight = true;
            try
            {
                manager.Height = clamped;
            }
            finally
            {
                isAutoSizingHeight = false;
            }
        }

        double EstimateManagerHeight()
        {
            if (error.IsVisible)
                return managerEstimatedChromeHeight + 44;
            if (allEntries.Count == 0)
                return managerEstimatedChromeHeight + managerEmptyBodyHeight;

            var rowsHeight = allEntries.Sum(entry =>
                !entry.IsAvailable || entry.ShowPerRowCountdown ? managerTallRowHeight : managerCompactRowHeight);
            return managerEstimatedChromeHeight + rowsHeight;
        }

        void RefineManagerHeightFromLayout()
        {
            if (isClosed || userResizedHeight || !manager.IsVisible)
                return;
            if (!string.IsNullOrWhiteSpace(searchBox.Text))
                return;

            manager.UpdateLayout();
            var chrome = rootLayout.Margin.Top + rootLayout.Margin.Bottom
                + headerBar.Bounds.Height + managerFooter.Bounds.Height
                + rootLayout.RowSpacing * 3
                + (error.IsVisible ? error.Bounds.Height : 0);
            if (chrome < 80)
                chrome = managerEstimatedChromeHeight;

            if (error.IsVisible)
            {
                SetAutoHeight(chrome + 16);
                return;
            }

            if (allEntries.Count == 0)
            {
                emptyState.Measure(new Size(Math.Max(320, manager.Width - rootLayout.Margin.Left - rootLayout.Margin.Right), double.PositiveInfinity));
                SetAutoHeight(chrome + Math.Max(emptyState.DesiredSize.Height, managerEmptyBodyHeight));
                return;
            }

            var realized = list.GetVisualDescendants().OfType<ListBoxItem>().ToArray();
            if (realized.Length == allEntries.Count && realized.All(item => item.Bounds.Height > 0))
            {
                var rowsHeight = realized.Sum(item => item.Bounds.Height + item.Margin.Top + item.Margin.Bottom);
                // Add a small 4px buffer so rounding never triggers an unnecessary scrollbar.
                SetAutoHeight(chrome + rowsHeight + 4);
            }
            else
            {
                SetAutoHeight(EstimateManagerHeight());
            }
        }

        void FitManagerHeight()
        {
            if (isClosed || userResizedHeight)
                return;

            SetAutoHeight(EstimateManagerHeight());
            if (manager.IsVisible)
                Dispatcher.UIThread.Post(RefineManagerHeightFromLayout, DispatcherPriority.Loaded);
        }

        manager.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.HeightProperty && manager.IsVisible && !isAutoSizingHeight)
                userResizedHeight = true;
        };

        void ApplyFilter(Guid? preferredSelectionId = null)
        {
            var query = searchBox.Text?.Trim() ?? "";
            clearSearch.IsVisible = query.Length > 0;

            var selectedId = preferredSelectionId ?? (list.SelectedItem as MfaProfileEntry)?.Id;
            visibleEntries = query.Length == 0
                ? allEntries.ToList()
                : allEntries.Where(entry => entry.SearchCorpus.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

            list.ItemsSource = visibleEntries;
            list.SelectedItem = selectedId.HasValue
                ? visibleEntries.FirstOrDefault(entry => entry.Id == selectedId.Value)
                : (visibleEntries.Count == 1 ? visibleEntries[0] : null);

            var hasError = error.IsVisible;
            var hasAny = allEntries.Count > 0;
            var hasVisible = visibleEntries.Count > 0;
            list.IsVisible = !hasError && hasVisible;
            emptyState.IsVisible = !hasError && !hasAny;
            noMatchesState.IsVisible = !hasError && hasAny && !hasVisible;

            if (hasError)
                summaryText.Text = "";
            else if (!hasAny)
                summaryText.Text = "";
            else if (query.Length > 0)
                summaryText.Text = string.Format(Localizer.Get("SshMfaSummaryFiltered"), visibleEntries.Count, allEntries.Count);
            else
                summaryText.Text = string.Format(Localizer.Get("SshMfaSummary"), allEntries.Count);
        }

        void Reload(Guid? selectedId = null)
        {
            try
            {
                var now = clock.GetUtcNow();
                var profiles = store.Read()
                    .OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();

                foreach (var previous in allEntries)
                    previous.ClearCode();

                allEntries = profiles.Select(profile =>
                {
                    var entry = new MfaProfileEntry(profile);
                    entry.ApplyCode(SshTotp.ReadCurrentCode(profile.EncryptedCredential, clock), now);
                    return entry;
                }).ToList();

                error.IsVisible = false;
                add.IsEnabled = true;
                searchBox.IsEnabled = true;
                SyncCountdownMode(now);
                ApplyFilter(selectedId);
                FitManagerHeight();
            }
            catch (Exception ex) when (IsStoreError(ex))
            {
                foreach (var previous in allEntries)
                    previous.ClearCode();
                allEntries = [];
                visibleEntries = [];
                list.ItemsSource = null;
                add.IsEnabled = false;
                searchBox.IsEnabled = false;
                ShowError(error, "SshMfaStoreError");
                SyncCountdownMode(clock.GetUtcNow());
                ApplyFilter();
                FitManagerHeight();
            }
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) =>
        {
            if (allEntries.Count == 0)
                return;

            var now = clock.GetUtcNow();
            var nowSeconds = now.ToUnixTimeSeconds();
            var nowTickMs = Environment.TickCount64;
            var periodMayHaveChanged = false;
            foreach (var entry in allEntries)
            {
                entry.ExpireFeedbackIfDue(nowTickMs);
                if (entry.DisplayedWindow is not { } window)
                    continue;

                if (nowSeconds < window.ValidFrom || nowSeconds >= window.ExpiresAt)
                {
                    var previousPeriod = entry.PeriodSeconds;
                    entry.ClearFeedback();
                    entry.ApplyCode(ReadCode(entry.Id), now);
                    if (entry.PeriodSeconds != previousPeriod)
                        periodMayHaveChanged = true;
                }
                else
                {
                    entry.UpdateCountdown(now);
                }
            }

            if (periodMayHaveChanged)
                SyncCountdownMode(now);
            else
                UpdateSharedCountdown(now);
        };

        manager.Opened += (_, _) =>
        {
            timer.Start();
            Dispatcher.UIThread.Post(RefineManagerHeightFromLayout, DispatcherPriority.Loaded);
        };
        manager.Closed += (_, _) =>
        {
            isClosed = true;
            timer.Stop();
            sharedPeriodSeconds = null;
            lastSharedRemainingSeconds = null;
            sharedRemainingText.Text = "";
            sharedCountdownRing.Progress = 0;
            sharedCountdownPill.IsVisible = false;
            foreach (var entry in allEntries)
                entry.ClearCode();
            allEntries = [];
            visibleEntries = [];
            list.ItemsSource = null;
        };

        searchBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
                ApplyFilter();
        };
        clearSearch.Click += (_, _) =>
        {
            searchBox.Text = "";
            searchBox.Focus();
        };
        resetSearchButton.Click += (_, _) =>
        {
            searchBox.Text = "";
            searchBox.Focus();
        };

        add.Click += async (_, _) =>
        {
            try { await EditAsync(null); }
            catch { ShowError(error, "SshMfaStoreError"); }
        };
        emptyAddButton.Click += async (_, _) =>
        {
            try { await EditAsync(null); }
            catch { ShowError(error, "SshMfaStoreError"); }
        };
        close.Click += (_, _) => manager.Close();

        list.DoubleTapped += async (_, e) =>
        {
            if (e.Source is not Visual source
                || source.FindAncestorOfType<Button>(includeSelf: true) is not null
                || source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is not MfaProfileEntry entry)
            {
                return;
            }

            e.Handled = true;
            try { await CopyEntryCodeAsync(entry); }
            catch { ShowError(error, "SshMfaStoreError"); }
        };

        manager.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.F && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                e.Handled = true;
                searchBox.Focus();
                searchBox.SelectAll();
                return;
            }

            if (e.Key == Key.Escape && searchBox.IsFocused && !string.IsNullOrEmpty(searchBox.Text))
            {
                e.Handled = true;
                searchBox.Text = "";
                return;
            }

            if (searchBox.IsFocused || list.SelectedItem is not MfaProfileEntry selected)
                return;

            try
            {
                if (e.Key == Key.C && e.KeyModifiers.HasFlag(KeyModifiers.Control))
                {
                    e.Handled = true;
                    await CopyEntryCodeAsync(selected);
                }
                else if (e.Key == Key.F2 && e.KeyModifiers == KeyModifiers.None)
                {
                    e.Handled = true;
                    await EditAsync(selected.Choice);
                }
                else if (e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None)
                {
                    e.Handled = true;
                    await RemoveAsync(selected);
                }
            }
            catch
            {
                ShowError(error, "SshMfaStoreError");
            }
        };

        Reload();
        return manager.ShowDialog(owner);
    }

    private static bool MatchesSearch(string name, string? prompt, string query)
    {
        var trimmed = query.Trim();
        if (trimmed.Length == 0)
            return true;
        return name.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(prompt) && prompt.Contains(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private static TextBlock CreateIcon(string glyph, double fontSize) => new()
    {
        Classes = { "icon" },
        FontSize = fontSize,
        Text = glyph,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        TextAlignment = TextAlignment.Center,
    };

    private static StackPanel CreateIconLabel(string glyph, string label, double iconSize) => new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 6,
        VerticalAlignment = VerticalAlignment.Center,
        Children =
        {
            CreateIcon(glyph, iconSize),
            new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center },
        },
    };

    internal static Window CreateEditor(SshMfaProfileStore store, SshMfaProfileChoice? profile,
        Func<Task<Stream?>>? pickQrImage = null)
    {
        var savedInput = profile?.Id is { } id ? store.TryGetProfile(id)?.Input : null;
        var savedMode = savedInput?.Mode ?? SshMfaInputMode.SshAuthentication;
        var name = new TextBox { Name = "SshMfaNameBox", Text = profile?.Name };
        var seed = new TextBox
        {
            Name = "SshMfaSeedBox",
            PasswordChar = '●',
            IsUndoEnabled = false,
            PlaceholderText = Localizer.Get(profile is null ? "SshMfaSeedPlaceholder" : "SshMfaKeepSeedPlaceholder"),
        };
        var error = CreateError();
        var save = new Button
        {
            Name = "SshMfaSaveButton",
            Content = Localizer.Get("DialogOk"),
            MinWidth = 88,
            IsDefault = true,
            Classes = { "accent" },
        };
        var cancel = new Button { Content = Localizer.Get("DialogCancel"), MinWidth = 88, IsCancel = true };
        var openQr = new Button
        {
            Name = "SshMfaOpenQrButton",
            Content = CreateIconLabel("\uEB9F", Localizer.Get("SshMfaQrOpen"), 12),
        };
        var pasteQr = new Button
        {
            Content = CreateIconLabel("\uE77F", Localizer.Get("SshMfaQrPaste"), 12),
        };
        var useKey = new Button { Content = Localizer.Get("SshMfaQrUseKey") };
        var accounts = new ComboBox
        {
            Name = "SshMfaQrAccounts",
            PlaceholderText = Localizer.Get("SshMfaQrChoose"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var checkList = new StackPanel { Name = "SshMfaQrImportChoices", Spacing = 4 };
        var checkScroll = new ScrollViewer
        {
            MaxHeight = 230,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = checkList,
        };
        var nameField = new StackPanel
        {
            Spacing = 6,
            Children = { new TextBlock { Text = Localizer.Get("Name"), Classes = { "label" } }, name },
        };
        var inputMode = new ComboBox
        {
            Name = "SshMfaInputMode",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[]
            {
                Localizer.Get("SshMfaInputAutoOption"),
                Localizer.Get("SshMfaInputMatchPrompt"),
                Localizer.Get("SshMfaInputOnShellOpen"),
            },
            SelectedIndex = Enum.IsDefined(savedMode) ? (int)savedMode : 0,
        };
        var inputPrompt = new TextBox
        {
            Name = "SshMfaInputPrompt",
            Text = savedInput?.Prompt,
            PlaceholderText = Localizer.Get("SshMfaInputPromptPlaceholder"),
            IsVisible = savedMode == SshMfaInputMode.MatchPrompt,
        };
        var inputHint = new TextBlock
        {
            Name = "SshMfaInputHint",
            Classes = { "hint" },
            TextWrapping = TextWrapping.Wrap,
        };

        SshMfaInputMode CurrentMode() =>
            inputMode.SelectedIndex < 0 ? SshMfaInputMode.SshAuthentication : (SshMfaInputMode)inputMode.SelectedIndex;

        void UpdateInputModeUi()
        {
            var mode = CurrentMode();
            inputPrompt.IsVisible = mode == SshMfaInputMode.MatchPrompt;
            inputHint.Text = mode switch
            {
                SshMfaInputMode.MatchPrompt => Localizer.Get("SshMfaInputMatchPromptHint"),
                SshMfaInputMode.OnShellOpen => Localizer.Get("SshMfaInputOnShellOpenHint"),
                _ => Localizer.Get("SshMfaInputAutoHint"),
            };
        }

        inputMode.SelectionChanged += (_, _) => UpdateInputModeUi();
        UpdateInputModeUi();

        var inputField = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = Localizer.Get("SshMfaInputMode"), Classes = { "label" } },
                inputMode,
                inputPrompt,
                inputHint,
            },
        };
        var manual = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = Localizer.Get("SshMfaSecretLabel"), Classes = { "label" } },
                seed,
            },
        };
        var accountLabel = new TextBlock { Classes = { "label" } };
        var selection = new StackPanel
        {
            Spacing = 6, IsVisible = false,
            Children = { accountLabel, accounts, checkScroll, useKey },
        };
        var qrButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { openQr, pasteQr },
        };
        var credentialCard = new Border
        {
            Classes = { "form-card" },
            Padding = new Thickness(14),
            Child = new StackPanel
            {
                Spacing = 10,
                Children = { manual, qrButtons, selection },
            },
        };
        var dialog = CreateWindow(profile is null ? "SshMfaAdd" : "SshMfaEditTitle",
            nameField, credentialCard, inputField, error, Buttons(save, cancel));

        IReadOnlyList<SshMfaQrReader.Account> imported = [];
        string[] labels = [];
        CheckBox[] checks = [];
        var suggestedName = "";
        var isReadingQr = false;
        bool IsBatchImport() => profile is null && imported.Count > 1;

        void UpdateSaveAvailability() =>
            save.IsEnabled = !isReadingQr && (IsBatchImport()
                ? checks.Any(check => check.IsChecked == true)
                : imported.Count == 0 || accounts.SelectedIndex >= 0);

        void ShowQrAccounts()
        {
            var batch = IsBatchImport();
            checkList.Children.Clear();
            checks = [];
            if (batch)
            {
                checks = labels.Select(label => new CheckBox
                {
                    Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                }).ToArray();
                foreach (var check in checks)
                    check.IsCheckedChanged += (_, _) => UpdateSaveAvailability();
                checkList.Children.AddRange(checks);
            }

            accounts.IsVisible = !batch;
            accounts.ItemsSource = batch ? null : labels;
            accounts.SelectedIndex = imported.Count == 1 ? 0 : -1;
            checkScroll.IsVisible = batch;
            nameField.IsVisible = !batch;
            manual.IsVisible = false;
            selection.IsVisible = true;
            accountLabel.Text = Localizer.Get(batch ? "SshMfaQrChooseMultiple" : "SshMfaQrAccount");
            save.Content = Localizer.Get(batch ? "SshMfaQrImportSelected" : "DialogOk");
            if (batch)
                checks[0].Focus();
            else
                accounts.Focus();
        }

        async Task ReadQrAsync(Func<Task<Stream?>> open, string? emptyError = null)
        {
            if (isReadingQr)
                return;
            isReadingQr = true;
            openQr.IsEnabled = pasteQr.IsEnabled = useKey.IsEnabled = false;
            UpdateSaveAvailability();
            try
            {
                using var image = await open();
                if (image is null)
                {
                    if (emptyError is not null && dialog.IsVisible)
                        ShowError(error, emptyError);
                    return;
                }

                var result = await Task.Run(() => SshMfaQrReader.Read(image, PasswordProtector.Encrypt));
                if (!dialog.IsVisible)
                    return;
                if (result is not { Count: > 0 })
                {
                    ShowError(error, result is null ? "SshMfaQrUnreadable" : "SshMfaQrNoAccounts");
                    return;
                }

                imported = result;
                var names = imported.Select((account, index) => account.Name.Length == 0
                    ? string.Format(Localizer.Get("SshMfaQrUnnamed"), index + 1) : account.Name).ToArray();
                var duplicates = names.GroupBy(label => label, StringComparer.OrdinalIgnoreCase)
                    .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                labels = names.Select((label, index) =>
                    duplicates.Contains(label) ? $"{label} ({index + 1})" : label).ToArray();
                seed.Clear();
                error.IsVisible = false;
                ShowQrAccounts();
            }
            catch (InvalidOperationException) when (MasterKeyService.Current is not { IsUnlocked: true })
            {
                if (dialog.IsVisible)
                    ShowError(error, "SshMfaEncryptionFailed");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                or InvalidDataException or InvalidOperationException or COMException or TimeoutException)
            {
                if (dialog.IsVisible)
                    ShowError(error, "SshMfaQrUnreadable");
            }
            finally
            {
                isReadingQr = false;
                openQr.IsEnabled = pasteQr.IsEnabled = useKey.IsEnabled = true;
                UpdateSaveAvailability();
            }
        }

        accounts.SelectionChanged += (_, _) =>
        {
            UpdateSaveAvailability();
            if (accounts.SelectedItem is string label && (string.IsNullOrWhiteSpace(name.Text) || name.Text == suggestedName))
                name.Text = suggestedName = label;
        };
        openQr.Click += async (_, _) =>
        {
            try { await ReadQrAsync(pickQrImage ?? (() => PickQrImageAsync(dialog))); }
            catch (Exception ex) { ShowError(error, ex.Message); }
        };
        pasteQr.Click += async (_, _) =>
        {
            try { await ReadQrAsync(() => ReadClipboardImageAsync(dialog), "SshMfaQrClipboardEmpty"); }
            catch (Exception ex) { ShowError(error, ex.Message); }
        };
        useKey.Click += (_, _) =>
        {
            imported = [];
            checks = [];
            labels = [];
            accounts.ItemsSource = null;
            checkList.Children.Clear();
            selection.IsVisible = false;
            manual.IsVisible = true;
            nameField.IsVisible = true;
            save.Content = Localizer.Get("DialogOk");
            if (name.Text == suggestedName)
                name.Clear();
            suggestedName = "";
            error.IsVisible = false;
            UpdateSaveAvailability();
            seed.Focus();
        };

        save.Click += (_, _) =>
        {
            if (!save.IsEnabled)
                return;

            var mode = CurrentMode();
            var promptText = mode == SshMfaInputMode.MatchPrompt ? inputPrompt.Text?.Trim() ?? "" : "";
            if (mode == SshMfaInputMode.MatchPrompt && promptText.Length == 0)
            {
                ShowError(error, "SshMfaInputPromptRequired");
                inputPrompt.Focus();
                return;
            }
            var inputSettings = new SshMfaInput(mode, promptText);

            if (IsBatchImport())
            {
                var selected = Enumerable.Range(0, checks.Length)
                    .Where(index => checks[index].IsChecked == true)
                    .Select(index => (labels[index], imported[index].EncryptedCredential))
                    .ToArray();
                try
                {
                    dialog.Close(store.AddBatch(selected, inputSettings)[0]);
                }
                catch (Exception ex) when (IsStoreError(ex))
                {
                    ShowError(error, "SshMfaStoreError");
                }
                return;
            }

            var profileName = name.Text?.Trim() ?? "";
            if (profileName.Length == 0)
            {
                ShowError(error, "SshMfaNameRequired");
                return;
            }

            string? encrypted = accounts.SelectedIndex >= 0
                ? imported[accounts.SelectedIndex].EncryptedCredential : null;
            var input = seed.Text?.Trim() ?? "";
            if (encrypted is null && (profile is null || input.Length > 0))
            {
                if (!SshTotp.TryParse(input, out var credential))
                {
                    ShowError(error, "SshMfaInvalidSeed");
                    return;
                }
                credential.Dispose();
                try { encrypted = PasswordProtector.Encrypt(input); }
                catch (InvalidOperationException)
                {
                    ShowError(error, "SshMfaEncryptionFailed");
                    return;
                }
                if (string.IsNullOrEmpty(encrypted))
                {
                    ShowError(error, "SshMfaEncryptionFailed");
                    return;
                }
            }
            try
            {
                if (store.Save(profile?.Id, profileName, encrypted, inputSettings) is { } savedId)
                    dialog.Close(savedId);
                else
                    ShowError(error, "SshMfaNameConflict");
            }
            catch (Exception ex) when (IsStoreError(ex))
            {
                ShowError(error, "SshMfaStoreError");
            }
        };
        cancel.Click += (_, _) => dialog.Close();
        dialog.Opened += (_, _) => name.Focus();
        dialog.Closed += (_, _) =>
        {
            imported = [];
            checks = [];
            accounts.ItemsSource = null;
            checkList.Children.Clear();
            seed.Clear();
        };
        return dialog;
    }

    private static async Task<Stream?> PickQrImageAsync(Window dialog)
    {
        var files = await dialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Localizer.Get("SshMfaQrOpen"),
            FileTypeFilter = [new FilePickerFileType(Localizer.Get("SshMfaQrImages"))
            {
                Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.webp", "*.gif"],
            }],
        });
        using var file = files.FirstOrDefault();
        return file is null ? null : await file.OpenReadAsync();
    }

    private static async Task<Stream?> ReadClipboardImageAsync(Window dialog)
    {
        if (dialog.Clipboard is not { } clipboard)
            return null;

        using var bitmap = await clipboard.TryGetBitmapAsync();
        if (bitmap is null)
            return null;
        if (!SshMfaQrReader.IsSupportedSize(bitmap.PixelSize.Width, bitmap.PixelSize.Height))
            throw new InvalidDataException();

        return await Task.Run(() =>
        {
            var image = new MemoryStream();
            try
            {
                bitmap.Save(image, PngBitmapEncoderOptions.Default);
                image.Position = 0;
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
        });
    }

    private static Window CreateWindow(string title, params Control[] controls)
    {
        var content = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        content.Children.AddRange(controls);
        return new Window
        {
            Title = Localizer.Get(title),
            Width = 470,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = content,
        };
    }

    private static StackPanel Buttons(params Button[] buttons)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };
        panel.Children.AddRange(buttons);
        return panel;
    }

    private static TextBlock CreateError()
    {
        var block = new TextBlock
        {
            Name = "SshMfaError",
            IsVisible = false,
            TextWrapping = TextWrapping.Wrap,
        };
        block[!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("DangerBrush");
        return block;
    }

    private static void ShowError(TextBlock error, string key)
    {
        error.Text = Localizer.Get(key);
        error.IsVisible = true;
    }

    private static bool IsStoreError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or TimeoutException;
}
