namespace Bread.Core.Tests;

using Bread.Core.Settings;

public sealed class SettingsSetupTests
{
    private static string CreateTempDirectory(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void FreshSettingsHaveWizardDefaultsAndSchemaVersionOne()
    {
        var settings = new AppSettings();

        Assert.Equal(1, AppSettings.CurrentSchemaVersion);
        Assert.Equal(1, settings.SchemaVersion);
        Assert.NotNull(settings.Setup);
        Assert.False(settings.Setup.Completed);
        Assert.Equal(SetupPreferences.ScenarioKeyboardMouse, settings.Setup.Scenario);
        Assert.Equal("keyboard-mouse", settings.Setup.Scenario);
        Assert.Equal(string.Empty, settings.Setup.TargetProcess);
        Assert.False(settings.Setup.KeyboardBlockingEnabled);
        Assert.False(settings.Setup.IntegrationsEnabled);
        Assert.Equal(0, settings.Setup.ResumeStep);
        Assert.Equal(SetupPreferences.WelcomeStep, settings.Setup.ResumeStep);
        Assert.Equal(SetupPreferences.FinishStep, SetupPreferences.MaxStepIndex);
        Assert.Empty(settings.Validate());
    }

    [Fact]
    public void MissingSettingsFileStartsWithWizardIncomplete()
    {
        var dir = CreateTempDirectory("bread-setup");
        try
        {
            var path = Path.Combine(dir, SettingsStore.FileName);
            var store = new SettingsStore(path);

            var loaded = store.Load();

            Assert.False(File.Exists(path));
            Assert.False(loaded.Setup.Completed);
            Assert.Equal(SetupPreferences.ScenarioKeyboardMouse, loaded.Setup.Scenario);
            Assert.Equal(0, loaded.Setup.ResumeStep);
            Assert.Null(store.LastLoadError);
            Assert.False(store.LastLoadRecoveredFromBackup);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void LegacyDocumentWithoutSetupSectionIsUpgradedToCompleted()
    {
        var dir = CreateTempDirectory("bread-setup");
        try
        {
            var path = Path.Combine(dir, SettingsStore.FileName);
            var store = new SettingsStore(path);

            // Legacy profile with a general block and existing content: no setup section,
            // section is upgraded while the retired uiMode field is ignored.
            File.WriteAllText(
                path,
                "{ \"schemaVersion\": 1, \"general\": { \"theme\": \"Dark\", \"startMinimized\": true } }");
            var withGeneral = store.Load();
            Assert.True(withGeneral.Setup.Completed);
            Assert.Equal("Dark", withGeneral.General.Theme);
            Assert.True(withGeneral.General.StartMinimized);
            Assert.Null(store.LastLoadError);

            // Legacy profile with no general block at all.
            File.WriteAllText(path, "{ \"schemaVersion\": 1 }");
            var bare = store.Load();
            Assert.True(bare.Setup.Completed);

            // Legacy profile that carried a retired uiMode still upgrades setup unchanged.
            File.WriteAllText(
                path,
                "{ \"schemaVersion\": 1, \"general\": { \"uiMode\": \"Simple\" }, \"performance\": { \"inputQueueCapacity\": 128 } }");
            var withUiMode = store.Load();
            Assert.True(withUiMode.Setup.Completed);
            Assert.Equal(128, withUiMode.Performance.InputQueueCapacity);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ModernDocumentWithSetupSectionKeepsWizardIncompleteAndPreservesFields()
    {
        var dir = CreateTempDirectory("bread-setup");
        try
        {
            var path = Path.Combine(dir, SettingsStore.FileName);
            var store = new SettingsStore(path);

            File.WriteAllText(
                path,
                """
                {
                  "schemaVersion": 1,
                  "general": { "uiMode": "Simple" },
                  "setup": {
                    "completed": false,
                    "scenario": "gamepad-passthrough",
                    "targetProcess": "  game.exe  ",
                    "keyboardBlockingEnabled": true,
                    "integrationsEnabled": true,
                    "resumeStep": 4
                  }
                }
                """);
            var loaded = store.Load();

            Assert.False(loaded.Setup.Completed);
            Assert.Equal(SetupPreferences.ScenarioGamepadPassthrough, loaded.Setup.Scenario);
            Assert.Equal("game.exe", loaded.Setup.TargetProcess);
            Assert.True(loaded.Setup.KeyboardBlockingEnabled);
            Assert.True(loaded.Setup.IntegrationsEnabled);
            Assert.Equal(4, loaded.Setup.ResumeStep);
            Assert.Null(store.LastLoadError);

            // Section name matching is case-insensitive, so an empty setup object is modern too.
            File.WriteAllText(path, "{ \"schemaVersion\": 1, \"Setup\": { } }");
            var emptySection = store.Load();
            Assert.False(emptySection.Setup.Completed);
            Assert.Equal(SetupPreferences.ScenarioKeyboardMouse, emptySection.Setup.Scenario);
            Assert.Equal(0, emptySection.Setup.ResumeStep);

            // A null target process is normalized to empty rather than failing validation.
            File.WriteAllText(
                path,
                "{ \"schemaVersion\": 1, \"setup\": { \"completed\": false, \"targetProcess\": null } }");
            var nullTarget = store.Load();
            Assert.Equal(string.Empty, nullTarget.Setup.TargetProcess);
            Assert.Null(store.LastLoadError);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SavedFreshProfileWithSetupSectionStaysIncompleteAfterReload()
    {
        var dir = CreateTempDirectory("bread-setup");
        try
        {
            var path = Path.Combine(dir, SettingsStore.FileName);
            var store = new SettingsStore(path);

            // Saving a brand-new profile writes the setup section, so the legacy upgrade
            // does not fire and the wizard still runs on the next launch.
            store.Save(new AppSettings());
            Assert.Contains("\"setup\"", File.ReadAllText(path));

            var loaded = store.Load();
            Assert.False(loaded.Setup.Completed);
            Assert.Null(store.LastLoadError);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void StoreRoundTripsAllSetupFieldsAndEdits()
    {
        var dir = CreateTempDirectory("bread-setup");
        try
        {
            var path = Path.Combine(dir, SettingsStore.FileName);
            var store = new SettingsStore(path);

            var settings = new AppSettings();
            settings.Setup.Completed = true;
            settings.Setup.Scenario = SetupPreferences.ScenarioCustom;
            settings.Setup.TargetProcess = "  C:\\Games\\Shooter\\shooter.exe  ";
            settings.Setup.KeyboardBlockingEnabled = true;
            settings.Setup.IntegrationsEnabled = true;
            settings.Setup.ResumeStep = 5;
            store.Save(settings);

            var loaded = store.Load();
            Assert.True(loaded.Setup.Completed);
            Assert.Equal(SetupPreferences.ScenarioCustom, loaded.Setup.Scenario);
            // Normalize trims on load.
            Assert.Equal("C:\\Games\\Shooter\\shooter.exe", loaded.Setup.TargetProcess);
            Assert.True(loaded.Setup.KeyboardBlockingEnabled);
            Assert.True(loaded.Setup.IntegrationsEnabled);
            Assert.Equal(5, loaded.Setup.ResumeStep);

            // Save -> edit -> Load: second save becomes the current profile, first is the backup.
            var edited = loaded.Clone();
            edited.Setup.Completed = false;
            edited.Setup.Scenario = SetupPreferences.ScenarioGamepadPassthrough;
            edited.Setup.TargetProcess = "pad.exe";
            edited.Setup.KeyboardBlockingEnabled = false;
            edited.Setup.IntegrationsEnabled = false;
            edited.Setup.ResumeStep = 2;
            store.Save(edited);

            var reloaded = store.Load();
            Assert.False(reloaded.Setup.Completed);
            Assert.Equal(SetupPreferences.ScenarioGamepadPassthrough, reloaded.Setup.Scenario);
            Assert.Equal("pad.exe", reloaded.Setup.TargetProcess);
            Assert.False(reloaded.Setup.KeyboardBlockingEnabled);
            Assert.False(reloaded.Setup.IntegrationsEnabled);
            Assert.Equal(2, reloaded.Setup.ResumeStep);

            // The previous save is preserved in the .bak and still carries the first state.
            var backup = new SettingsStore(SettingsStore.GetBackupPath(path));
            var fromBackup = backup.Load();
            Assert.True(fromBackup.Setup.Completed);
            Assert.Equal(SetupPreferences.ScenarioCustom, fromBackup.Setup.Scenario);
            Assert.Equal(5, fromBackup.Setup.ResumeStep);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void WizardAnswersRoundTripThroughStore()
    {
        var dir = CreateTempDirectory("bread-setup");
        try
        {
            var path = Path.Combine(dir, SettingsStore.FileName);
            var store = new SettingsStore(path);

            var wizardResult = new AppSettings();
            wizardResult.Setup.Completed = true;
            wizardResult.Setup.ResumeStep = SetupPreferences.WelcomeStep;
            wizardResult.Setup.Scenario = SetupPreferences.ScenarioKeyboardMouse;
            wizardResult.Setup.KeyboardBlockingEnabled = true;
            wizardResult.Setup.IntegrationsEnabled = false;
            wizardResult.Setup.TargetProcess = "game.exe";
            store.Save(wizardResult);

            var loaded = store.Load();
            Assert.True(loaded.Setup.Completed);
            Assert.Equal(0, loaded.Setup.ResumeStep);
            Assert.Equal(SetupPreferences.ScenarioKeyboardMouse, loaded.Setup.Scenario);
            Assert.True(loaded.Setup.KeyboardBlockingEnabled);
            Assert.False(loaded.Setup.IntegrationsEnabled);
            Assert.Equal("game.exe", loaded.Setup.TargetProcess);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ValidateRejectsInvalidSetupValuesAndAcceptsValidModel()
    {
        var settings = new AppSettings();
        settings.Setup.Scenario = "keyboard-mouse";
        settings.Setup.ResumeStep = SetupPreferences.WelcomeStep;
        Assert.Empty(settings.Validate());

        settings.Setup.Scenario = SetupPreferences.ScenarioGamepadPassthrough;
        settings.Setup.ResumeStep = SetupPreferences.FinishStep;
        Assert.Empty(settings.Validate());

        settings.Setup.Scenario = SetupPreferences.ScenarioCustom;
        settings.Setup.ResumeStep = 3;
        Assert.Empty(settings.Validate());

        settings.Setup.Scenario = "console";
        var scenarioErrors = settings.Validate();
        Assert.Contains(scenarioErrors, error => error.Contains("Setup scenario"));

        settings.Setup.Scenario = SetupPreferences.ScenarioKeyboardMouse;
        settings.Setup.ResumeStep = -1;
        Assert.Contains(settings.Validate(), error => error.Contains("Setup resume step"));

        settings.Setup.ResumeStep = SetupPreferences.MaxStepIndex + 1;
        Assert.Contains(settings.Validate(), error => error.Contains("Setup resume step"));

        settings.Setup.ResumeStep = SetupPreferences.MaxStepIndex;
        Assert.Empty(settings.Validate());

        settings.Setup.TargetProcess = new string('a', 261);
        Assert.Contains(settings.Validate(), error => error.Contains("Setup target process"));

        settings.Setup.TargetProcess = new string('a', 260);
        Assert.Empty(settings.Validate());
    }

    [Fact]
    public void NormalizeTrimsTargetProcessAndClampsResumeStep()
    {
        var settings = new AppSettings();
        settings.Setup.TargetProcess = "   game.exe   ";
        settings.Setup.ResumeStep = 99;
        settings.Normalize();
        Assert.Equal("game.exe", settings.Setup.TargetProcess);
        Assert.Equal(SetupPreferences.MaxStepIndex, settings.Setup.ResumeStep);

        settings.Setup.ResumeStep = -5;
        settings.Normalize();
        Assert.Equal(SetupPreferences.WelcomeStep, settings.Setup.ResumeStep);

        // Validation fills a null target process so Normalize does not throw afterwards.
        settings.Setup.TargetProcess = null!;
        Assert.Empty(settings.Validate());
        Assert.Equal(string.Empty, settings.Setup.TargetProcess);
        settings.Normalize();
        Assert.Equal(string.Empty, settings.Setup.TargetProcess);

        // Null Setup section is filled with defaults by Validate.
        settings.Setup = null!;
        Assert.Empty(settings.Validate());
        Assert.NotNull(settings.Setup);
        Assert.False(settings.Setup.Completed);
        settings.Normalize();
        Assert.Equal(SetupPreferences.ScenarioKeyboardMouse, settings.Setup.Scenario);
    }

    [Fact]
    public void CloneDetachesSetupSection()
    {
        var original = new AppSettings();
        original.Setup.Completed = true;
        original.Setup.Scenario = SetupPreferences.ScenarioCustom;
        original.Setup.TargetProcess = "game.exe";
        original.Setup.KeyboardBlockingEnabled = true;
        original.Setup.IntegrationsEnabled = true;
        original.Setup.ResumeStep = 4;

        var clone = original.Clone();
        Assert.NotSame(original.Setup, clone.Setup);

        clone.Setup.Completed = false;
        clone.Setup.Scenario = SetupPreferences.ScenarioGamepadPassthrough;
        clone.Setup.TargetProcess = "other.exe";
        clone.Setup.KeyboardBlockingEnabled = false;
        clone.Setup.IntegrationsEnabled = false;
        clone.Setup.ResumeStep = 1;

        Assert.True(original.Setup.Completed);
        Assert.Equal(SetupPreferences.ScenarioCustom, original.Setup.Scenario);
        Assert.Equal("game.exe", original.Setup.TargetProcess);
        Assert.True(original.Setup.KeyboardBlockingEnabled);
        Assert.True(original.Setup.IntegrationsEnabled);
        Assert.Equal(4, original.Setup.ResumeStep);
    }

    [Fact]
    public void BackupRecoveryAppliesLegacySetupRuleWhenBackupLacksSetup()
    {
        var dir = CreateTempDirectory("bread-setup");
        try
        {
            var path = Path.Combine(dir, SettingsStore.FileName);
            var store = new SettingsStore(path);

            // Backup is a legacy document (no setup section and a retired uiMode field).
            File.WriteAllText(
                SettingsStore.GetBackupPath(path),
                "{ \"schemaVersion\": 1, \"general\": { \"theme\": \"Dark\" } }");
            File.WriteAllText(path, "{ not json");

            var recovered = store.Load();

            Assert.True(store.LastLoadRecoveredFromBackup);
            Assert.NotNull(store.LastLoadError);
            Assert.True(recovered.Setup.Completed);
            Assert.Equal("Dark", recovered.General.Theme);

            // When the backup is modern with setup completed=false, recovery keeps it incomplete.
            File.WriteAllText(
                SettingsStore.GetBackupPath(path),
                "{ \"schemaVersion\": 1, \"setup\": { \"completed\": false, \"scenario\": \"custom\", \"resumeStep\": 3 } }");
            var modernRecovered = store.Load();
            Assert.True(store.LastLoadRecoveredFromBackup);
            Assert.False(modernRecovered.Setup.Completed);
            Assert.Equal(SetupPreferences.ScenarioCustom, modernRecovered.Setup.Scenario);
            Assert.Equal(3, modernRecovered.Setup.ResumeStep);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
