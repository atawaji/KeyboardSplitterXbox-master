namespace Bread.Core.Tests;

using Bread.Core.Settings;
using Bread.Core.Translation;

public sealed class SettingsPhase8Tests
{
    [Theory]
    [InlineData("Ctrl+Alt+F9", "Ctrl+Alt+F9")]
    [InlineData("alt + shift + a", "Alt+Shift+A")]
    [InlineData("Win+Space", "Win+Space")]
    [InlineData("Ctrl+Num5", "Ctrl+Num5")]
    [InlineData("F12", "F12")]
    [InlineData("Control+PageUp", "Ctrl+PageUp")]
    public void GestureParsesAndNormalizesToCanonicalSpelling(string input, string expected)
    {
        Assert.True(HotkeyGesture.TryParse(input, out var gesture));
        Assert.Equal(expected, gesture.Normalized);
        Assert.True(gesture.IsValid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ctrl+Alt")]
    [InlineData("A+B")]
    [InlineData("Ctrl+Shift+Ctrl")]
    [InlineData("Hyper+F1")]
    [InlineData("F25")]
    public void GestureRejectsInvalidChords(string input)
    {
        Assert.False(HotkeyGesture.TryParse(input, out _));
    }

    [Fact]
    public void GestureEqualityIgnoresModifierOrderForConflicts()
    {
        Assert.True(HotkeyGesture.TryParse("Ctrl+Alt+F9", out var first));
        Assert.True(HotkeyGesture.TryParse("Alt+Ctrl+F9", out var second));
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Fact]
    public void ValidateRejectsDuplicateGesturesAndUnknownActions()
    {
        var settings = new AppSettings();
        settings.Hotkeys.Bindings["ToggleEmulation"] = "Ctrl+Alt+F9";
        settings.Hotkeys.Bindings["EmergencyStop"] = "Alt+Ctrl+F9";
        settings.Hotkeys.Bindings["NotAnAction"] = "Ctrl+F1";

        var errors = settings.Validate();

        Assert.Contains(errors, error => error.Contains("both ToggleEmulation and EmergencyStop"));
        Assert.Contains(errors, error => error.Contains("Unknown hotkey action"));
    }

    [Fact]
    public void ValidateFlagsOutOfRangeValuesAndUnknownTheme()
    {
        var settings = new AppSettings();
        settings.General.Theme = "Solarized";
        settings.General.Language = "fr-FR";
        settings.Performance.InputQueueCapacity = 2;
        settings.Performance.MovementQueueCapacity = 99999;
        settings.Performance.StuckKeyTimeoutSeconds = 0;
        settings.Input.MouseMoveDeadZone = 99;
        settings.Profiles.PollIntervalSeconds = 99;
        settings.Diagnostics.RefreshIntervalMs = 10;

        var errors = settings.Validate();

        Assert.Contains(errors, error => error.Contains("Theme"));
        Assert.Contains(errors, error => error.Contains("Language"));
        Assert.Contains(errors, error => error.Contains("Input queue capacity"));
        Assert.Contains(errors, error => error.Contains("Movement queue capacity"));
        Assert.Contains(errors, error => error.Contains("Stuck-key timeout"));
        Assert.Contains(errors, error => error.Contains("dead zone"));
        Assert.Contains(errors, error => error.Contains("poll interval"));
        Assert.Contains(errors, error => error.Contains("Diagnostics refresh"));
    }

    [Fact]
    public void StoreRoundTripsAndKeepsBackup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bread-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, SettingsStore.FileName);
            var store = new SettingsStore(path);
            var settings = new AppSettings();
            settings.General.Theme = "Dark";
            settings.General.StartMinimized = true;
            settings.Hotkeys.Bindings["ToggleEmulation"] = "alt+ctrl+f9";
            store.Save(settings);

            var loaded = store.Load();
            Assert.Equal("Dark", loaded.General.Theme);
            Assert.True(loaded.General.StartMinimized);
            Assert.Equal("Ctrl+Alt+F9", loaded.Hotkeys.Bindings["ToggleEmulation"]);
            Assert.False(store.LastLoadRecoveredFromBackup);

            settings.General.Theme = "Light";
            store.Save(settings);
            Assert.True(File.Exists(SettingsStore.GetBackupPath(path)));
            Assert.Equal("Dark", store.Load().General.Theme == "Light" ? "Dark" : "unexpected");

            File.WriteAllText(path, "{not json");
            var recovered = store.Load();
            Assert.True(store.LastLoadRecoveredFromBackup);
            Assert.Equal("Dark", recovered.General.Theme);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void StoreRejectsInvalidSettingsAndCorruptFilesFallBackToDefaults()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bread-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, SettingsStore.FileName);
            var store = new SettingsStore(path);
            var invalid = new AppSettings();
            invalid.Performance.InputQueueCapacity = 1;
            Assert.Throws<InvalidDataException>(() => store.Save(invalid));
            Assert.False(File.Exists(path));

            File.WriteAllText(path, "{ bad");
            var loaded = store.Load();
            Assert.NotNull(store.LastLoadError);
            Assert.Equal("Asynchronous", loaded.Performance.ProcessingMode.ToString());
            Assert.Equal("System", loaded.General.Theme);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void FreshSettingsHaveNoRetiredUiModeProperty()
    {
        var settings = new AppSettings();

        Assert.Null(typeof(GeneralSettings).GetProperty("UiMode"));
        Assert.Empty(settings.Validate());
    }

    [Fact]
    public void StoreIgnoresAndDropsRetiredUiModeOnSave()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bread-uimode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, SettingsStore.FileName);
            File.WriteAllText(
                path,
                "{ \"schemaVersion\": 1, \"general\": { \"theme\": \"Dark\", \"uiMode\": \"Compact\" } }");
            var store = new SettingsStore(path);

            var loaded = store.Load();

            Assert.Equal("Dark", loaded.General.Theme);
            Assert.Null(store.LastLoadError);

            store.Save(loaded);
            Assert.False(File.ReadAllText(path).Contains("uiMode", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OnboardingDismissalsCloneNormalizeAndValidate()
    {
        var settings = new AppSettings();
        Assert.Empty(settings.Onboarding.DismissedPages);
        Assert.Empty(settings.Validate());

        settings.Onboarding.DismissedPages.AddRange(new[] { " Presets ", "presets", "", "Macros" });
        Assert.Empty(settings.Validate());
        settings.Normalize();
        Assert.Equal(new[] { "Presets", "Macros" }, settings.Onboarding.DismissedPages);

        var clone = settings.Clone();
        clone.Onboarding.DismissedPages.Clear();
        Assert.Equal(new[] { "Presets", "Macros" }, settings.Onboarding.DismissedPages);

        var invalid = new AppSettings();
        invalid.Onboarding.DismissedPages.Add(new string('x', OnboardingPreferences.MaxPageKeyLength + 1));
        Assert.Contains(invalid.Validate(), error => error.Contains("Onboarding page keys"));
        invalid.Onboarding.DismissedPages.AddRange(Enumerable.Repeat("Page", OnboardingPreferences.MaxDismissedPages));
        Assert.Contains(invalid.Validate(), error => error.Contains("onboarding pages can be dismissed"));
    }

    [Fact]
    public void BuildSplitterOptionsUsesPersistedPerformanceValues()
    {
        var settings = new AppSettings();
        settings.Performance.ProcessingMode = ProcessingMode.LowLatency;
        settings.Performance.InputQueueCapacity = 128;
        settings.Performance.MovementQueueCapacity = 32;
        settings.Performance.StuckKeyTimeoutSeconds = 4;

        var options = settings.BuildSplitterOptions();

        Assert.Equal(ProcessingMode.LowLatency, options.Mode);
        Assert.Equal(128, options.InputQueueCapacity);
        Assert.Equal(32, options.MovementQueueCapacity);
        Assert.Equal(TimeSpan.FromSeconds(4), options.StuckKeyTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(100), options.StuckKeySweepInterval);
    }
}
