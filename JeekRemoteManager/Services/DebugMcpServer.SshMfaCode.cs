using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekRemoteManager.Views;

namespace JeekRemoteManager.Services;

internal static partial class DebugMcpServer
{
    private static async Task<JsonObject> SshMfaCodeCheckAsync()
    {
        if (!DebugInstanceContext.IsDebugBuild)
            return ToolText("Run this probe in a Debug instance.", true);

        const string seed = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";
        const string customSetup = "otpauth://totp/Fixture?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZA"
            + "&algorithm=SHA256&digits=8&period=60";
        var root = Path.Combine(Path.GetTempPath(), "jrm-mfa-code-" + Guid.NewGuid().ToString("N"));
        var store = new SshMfaProfileStore(root);
        var standard = store.Save(null, "Standard", PasswordProtector.Encrypt(seed))!.Value;
        var secondStandard = store.Save(null, "Second30s", PasswordProtector.Encrypt("JBSWY3DPEHPK3PXP"))!.Value;
        var locked = store.Save(null, "Unreadable", MasterKeyService.EncryptWithPassword("different fixture master", seed))!.Value;
        var clock = new MfaCodeProbeClock { Now = DateTimeOffset.FromUnixTimeSeconds(59) };
        var checks = new Dictionary<string, bool>();

        // Phase 1: All readable profiles share the same 30s period -> unified top countdown, per-row countdown hidden.
        var uniformState = await OnUiAsync(() =>
        {
            var owner = new Window { Width = 480, Height = 300, ShowInTaskbar = false };
            owner.Show();
            var closed = SshMfaDialog.ShowManagerAsync(owner, store, (_, _, _) => Task.FromResult(false), clock, _ => Task.CompletedTask);
            return (Owner: owner, Manager: owner.OwnedWindows.Single(), Closed: closed);
        });
        try
        {
            await OnUiAsync(() =>
            {
                uniformState.Manager.UpdateLayout();
                T FindUniform<T>(string name) where T : Control =>
                    uniformState.Manager.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
                ListBoxItem UniformRow(Guid id) =>
                    FindUniform<ListBox>("SshMfaProfileList").GetVisualDescendants().OfType<ListBoxItem>()
                        .Single(item => item.DataContext is SshMfaDialog.MfaProfileEntry entry && entry.Id == id);
                TextBlock UniformRowRemaining(Guid id) =>
                    UniformRow(id).GetVisualDescendants().OfType<TextBlock>()
                        .Single(tb => tb.Name == SshMfaDialog.RowRemainingElementName);

                var pill = FindUniform<Border>(SshMfaDialog.SharedCountdownPillElementName);
                var sharedRemaining = FindUniform<TextBlock>(SshMfaDialog.SharedRemainingElementName);
                checks["sharedCountdownShownWhenPeriodsMatch"] =
                    pill.IsVisible
                    && Math.Abs(pill.Bounds.Height - 32) <= 1.0
                    && sharedRemaining.Text == string.Format(Localizer.Get("SshMfaCodeRemaining"), 1);
                checks["perRowCountdownHiddenWhenPeriodsMatch"] =
                    !UniformRowRemaining(standard).IsEffectivelyVisible
                    && !UniformRowRemaining(secondStandard).IsEffectivelyVisible
                    && UniformRowRemaining(locked).IsEffectivelyVisible
                    && UniformRowRemaining(locked).Text == Localizer.Get("SshMfaCodeUnavailable");
                checks["managerHeightFitsThreeEntriesWithoutExcessWhitespace"] =
                    uniformState.Manager.Height >= 310 && uniformState.Manager.Height <= 420;

                clock.Now = DateTimeOffset.FromUnixTimeSeconds(60);
                return true;
            });

            var sharedRefreshed = false;
            var uniformDeadline = Environment.TickCount64 + 2_000;
            while (!sharedRefreshed && Environment.TickCount64 < uniformDeadline)
            {
                await Task.Delay(50);
                sharedRefreshed = await OnUiAsync(() =>
                    uniformState.Manager.GetVisualDescendants().OfType<TextBlock>()
                        .Single(tb => tb.Name == SshMfaDialog.SharedRemainingElementName).Text
                    == string.Format(Localizer.Get("SshMfaCodeRemaining"), 30));
            }
            checks["sharedCountdownRefreshesWithClock"] = sharedRefreshed;
        }
        finally
        {
            await OnUiAsync(() =>
            {
                if (uniformState.Manager.IsVisible)
                    uniformState.Manager.Close();
                uniformState.Owner.Close();
                return true;
            });
            await uniformState.Closed;
        }

        // Phase 2: Mixed periods (30s + 60s) -> unified countdown hidden, per-row countdowns shown independently.
        store.Remove(secondStandard);
        var custom = store.Save(null, "Custom", PasswordProtector.Encrypt(customSetup),
            new SshMfaInput(SshMfaInputMode.MatchPrompt, "2nd Password:"))!.Value;
        clock.Now = DateTimeOffset.FromUnixTimeSeconds(59);
        string? copied = null;
        var copyCount = 0;
        var state = await OnUiAsync(() =>
        {
            var owner = new Window { Width = 480, Height = 300, ShowInTaskbar = false };
            owner.Show();
            var closed = SshMfaDialog.ShowManagerAsync(owner, store, (_, _, _) => Task.FromResult(false), clock, value =>
            {
                copied = value;
                copyCount++;
                return Task.CompletedTask;
            });
            return (Owner: owner, Manager: owner.OwnedWindows.Single(), Closed: closed);
        });

        T Find<T>(string name) where T : Control =>
            state.Manager.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
        ListBoxItem RowItem(Guid id)
        {
            state.Manager.UpdateLayout();
            return Find<ListBox>("SshMfaProfileList").GetVisualDescendants().OfType<ListBoxItem>()
                .Single(item => item.DataContext is SshMfaDialog.MfaProfileEntry entry && entry.Id == id);
        }
        T RowControl<T>(Guid id, string name) where T : Control =>
            RowItem(id).GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
        TextBlock RowCode(Guid id) => RowControl<TextBlock>(id, SshMfaDialog.CurrentCodeElementName);
        string RowRemaining(Guid id) => RowControl<TextBlock>(id, SshMfaDialog.RowRemainingElementName).Text ?? "";
        Button RowCopy(Guid id) => RowControl<Button>(id, SshMfaDialog.RowCopyButtonElementName);
        Button RowEdit(Guid id) => RowControl<Button>(id, SshMfaDialog.RowEditButtonElementName);
        Button RowRemove(Guid id) => RowControl<Button>(id, SshMfaDialog.RowRemoveButtonElementName);
        TextBlock RowFeedback(Guid id) => RowControl<TextBlock>(id, SshMfaDialog.RowFeedbackElementName);
        void DoubleTap(Control source)
        {
            var pointer = new Pointer(0, PointerType.Mouse, true);
            var pressed = new PointerPressedEventArgs(source, pointer, state.Manager, default, 1,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None, 2);
            source.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, pressed));
        }

        var codeBlocksBeforeClose = Array.Empty<TextBlock>();
        try
        {
            await OnUiAsync(() =>
            {
                state.Manager.UpdateLayout();
                var standardCodeAt59 = RowCode(standard).Text;
                var customCodeAt59 = RowCode(custom).Text;
                checks["sharedCountdownHiddenWhenPeriodsDiffer"] =
                    !Find<Border>(SshMfaDialog.SharedCountdownPillElementName).IsVisible;
                checks["allEntriesDisplayCodeAndCountdownIndependently"] =
                    standardCodeAt59 == "287 082"
                    && RowControl<TextBlock>(standard, SshMfaDialog.RowRemainingElementName).IsEffectivelyVisible
                    && RowRemaining(standard) == string.Format(Localizer.Get("SshMfaCodeRemaining"), 1)
                    && RowCopy(standard).IsEnabled
                    && !string.IsNullOrEmpty(customCodeAt59) && customCodeAt59.Length == 9 && customCodeAt59[4] == ' '
                    && RowControl<TextBlock>(custom, SshMfaDialog.RowRemainingElementName).IsEffectivelyVisible
                    && RowRemaining(custom) == string.Format(Localizer.Get("SshMfaCodeRemaining"), 1)
                    && RowCopy(custom).IsEnabled;

                checks["unreadableEntryShowsUnavailableAndDisablesOnlyCopy"] =
                    RowCode(locked).Text == "—"
                    && RowRemaining(locked) == Localizer.Get("SshMfaCodeUnavailable")
                    && !RowCopy(locked).IsEnabled
                    && RowEdit(locked).IsEnabled
                    && RowRemove(locked).IsEnabled;

                var list = Find<ListBox>("SshMfaProfileList");
                var searchBox = Find<TextBox>("SshMfaSearchBox");
                var addButton = Find<Button>("SshMfaAddButton");
                checks["rowLayoutFitsWithoutHorizontalOverflow"] =
                    Math.Abs(searchBox.Bounds.Height - 32) <= 1.0
                    && Math.Abs(addButton.Bounds.Height - 32) <= 1.0
                    && new[] { standard, custom, locked }.All(id =>
                    {
                        var item = RowItem(id);
                        var copy = RowCopy(id);
                        var edit = RowEdit(id);
                        var remove = RowRemove(id);
                        return item.Bounds.Width > 0 && item.Bounds.Width <= list.Bounds.Width + 1
                            && copy.Bounds.Width >= 80 && Math.Abs(copy.Bounds.Height - 32) <= 1.0
                            && edit.Bounds.Width >= 70 && Math.Abs(edit.Bounds.Height - 32) <= 1.0
                            && remove.Bounds.Width >= 30 && Math.Abs(remove.Bounds.Height - 32) <= 1.0;
                    });

                var tree = new StringBuilder();
                var count = 0;
                AppendVisual(tree, state.Manager, 0, 24, null, ref count);
                var visualText = tree.ToString();
                checks["visualTreeOmitsAllCodes"] =
                    visualText.Contains(SshMfaDialog.CurrentCodeElementName, StringComparison.Ordinal)
                    && !visualText.Contains("287 082", StringComparison.Ordinal)
                    && !visualText.Contains("287082", StringComparison.Ordinal)
                    && !visualText.Contains(customCodeAt59!, StringComparison.Ordinal)
                    && !visualText.Contains(customCodeAt59!.Replace(" ", ""), StringComparison.Ordinal);

                clock.Now = DateTimeOffset.FromUnixTimeSeconds(60);
                return true;
            });

            var refreshed = false;
            var deadline = Environment.TickCount64 + 2_000;
            while (!refreshed && Environment.TickCount64 < deadline)
            {
                await Task.Delay(50);
                refreshed = await OnUiAsync(() =>
                    RowCode(standard).Text == "359 152" && RowCode(custom).Text == "4611 9246");
            }
            checks["allEntriesRefreshIndependentlyWithoutInteraction"] = refreshed;

            await OnUiAsync(() =>
            {
                checks["differentPeriodsDisplaySimultaneously"] =
                    RowRemaining(standard) == string.Format(Localizer.Get("SshMfaCodeRemaining"), 30)
                    && RowRemaining(custom) == string.Format(Localizer.Get("SshMfaCodeRemaining"), 60);

                clock.Now = DateTimeOffset.FromUnixTimeSeconds(90);
                RowCopy(standard).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                checks["rowCopyUsesNewPeriodAndCopiesRawDigits"] =
                    copied == "969429" && RowCode(standard).Text == "969 429";
                checks["copyFeedbackShownOnlyOnCopiedRow"] =
                    RowFeedback(standard).IsVisible && !RowFeedback(custom).IsVisible;

                RowEdit(custom).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var editor = state.Manager.OwnedWindows.SingleOrDefault();
                checks["rowEditOpensMatchingProfileDirectly"] =
                    editor is not null
                    && editor.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "SshMfaNameBox").Text == "Custom";
                editor?.Close();

                var list = Find<ListBox>("SshMfaProfileList");
                DoubleTap(list);
                DoubleTap(RowEdit(custom));
                checks["doubleTapOnBackgroundOrButtonsDoesNotCopy"] = copyCount == 1;

                clock.Now = DateTimeOffset.FromUnixTimeSeconds(120);
                DoubleTap(RowControl<TextBlock>(custom, SshMfaDialog.RowNameElementName));
                checks["doubleTapOnRowCopiesNewPeriodAndMovesFeedback"] =
                    copied == "30882438"
                    && RowCode(custom).Text == "3088 2438"
                    && RowFeedback(custom).IsVisible
                    && !RowFeedback(standard).IsVisible
                    && state.Manager.OwnedWindows.Count == 0;

                DoubleTap(RowControl<TextBlock>(locked, SshMfaDialog.RowNameElementName));
                checks["doubleTapOnUnreadableRowDoesNotCopy"] =
                    copyCount == 2 && RowCode(locked).Text == "—" && !RowCopy(locked).IsEnabled;

                var search = Find<TextBox>("SshMfaSearchBox");
                search.Text = "2nd Password";
                state.Manager.UpdateLayout();
                checks["searchFiltersByNameOrPrompt"] =
                    list.ItemCount == 1
                    && list.Items.OfType<SshMfaDialog.MfaProfileEntry>().Single().Id == custom;

                search.Text = "nonexistent-mfa-query";
                state.Manager.UpdateLayout();
                checks["emptySearchResultShowsNoMatchesState"] =
                    Find<Border>("SshMfaNoMatchesState").IsVisible && !list.IsVisible;

                Find<Button>("SshMfaNoMatchesClearButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                state.Manager.UpdateLayout();
                checks["clearSearchRestoresAllRows"] =
                    list.IsVisible && list.ItemCount == 3 && string.IsNullOrEmpty(search.Text);

                codeBlocksBeforeClose = state.Manager.GetVisualDescendants().OfType<TextBlock>()
                    .Where(tb => tb.Name == SshMfaDialog.CurrentCodeElementName)
                    .ToArray();
                return true;
            });

            await OnUiAsync(() =>
            {
                state.Manager.Close();
                return true;
            });
            await state.Closed;

            checks["closingWindowClearsAllDisplayedCodes"] = await OnUiAsync(() =>
                codeBlocksBeforeClose.Length == 3 && codeBlocksBeforeClose.All(tb => string.IsNullOrEmpty(tb.Text)));

            // Phase 3: Verify compact height for 1 entry and capped height for many entries.
            var singleRoot = Path.Combine(Path.GetTempPath(), "jrm-mfa-size-" + Guid.NewGuid().ToString("N"));
            try
            {
                var sizeStore = new SshMfaProfileStore(singleRoot);
                sizeStore.Save(null, "OnlyOne", PasswordProtector.Encrypt(seed));
                var singleHeight = await MeasureManagerHeightAsync(sizeStore, clock);
                for (var i = 0; i < 10; i++)
                    sizeStore.Save(null, $"Entry {i}", PasswordProtector.Encrypt(seed));
                var manyHeight = await MeasureManagerHeightAsync(sizeStore, clock);
                checks["managerHeightAdaptsToEntryCount"] =
                    singleHeight <= 260
                    && manyHeight > singleHeight + 250
                    && manyHeight <= 580;
            }
            finally
            {
                if (Directory.Exists(singleRoot))
                    try { Directory.Delete(singleRoot, recursive: true); } catch (IOException) { }
            }

            var passed = checks.Values.All(value => value);
            return ToolText($"{(passed ? "PASS" : "FAIL")}: SSH MFA code display and copy\n"
                + string.Join("\n", checks.Select(check => $"{check.Key}={check.Value}")), !passed);
        }
        finally
        {
            await OnUiAsync(() =>
            {
                if (state.Manager.IsVisible)
                    state.Manager.Close();
                state.Owner.Close();
                return true;
            });
            await state.Closed;
            if (Directory.Exists(root))
                try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static async Task<double> MeasureManagerHeightAsync(SshMfaProfileStore store, TimeProvider clock)
    {
        var opened = await OnUiAsync(() =>
        {
            var owner = new Window { Width = 480, Height = 300, ShowInTaskbar = false };
            owner.Show();
            var closed = SshMfaDialog.ShowManagerAsync(owner, store, (_, _, _) => Task.FromResult(false), clock, _ => Task.CompletedTask);
            return (Owner: owner, Manager: owner.OwnedWindows.Single(), Closed: closed);
        });
        try
        {
            await Task.Delay(120);
            return await OnUiAsync(() =>
            {
                opened.Manager.UpdateLayout();
                return opened.Manager.Height;
            });
        }
        finally
        {
            await OnUiAsync(() =>
            {
                if (opened.Manager.IsVisible)
                    opened.Manager.Close();
                opened.Owner.Close();
                return true;
            });
            await opened.Closed;
        }
    }

    private sealed class MfaCodeProbeClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
