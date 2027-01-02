namespace Bread.Infrastructure.Tests;

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Bread.Core.Masking;
using Bread.Infrastructure.Masking;

public class HidShimMaskingServiceTests
{
    private static string CmdPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        "cmd.exe");

    private static string CurrentProcessName => Process.GetCurrentProcess().ProcessName;

    [Fact]
    public void Options_Defaults_UseApplyAndClearTemplates()
    {
        var options = new HidShimOptions();

        Assert.Null(options.ExecutablePath);
        Assert.Null(options.ConfigDirectory);
        Assert.Equal("apply --config \"{config}\"", options.ApplyArguments);
        Assert.Equal("clear --config \"{config}\"", options.ClearArguments);
        Assert.Equal(TimeSpan.FromSeconds(10), options.CommandTimeout);
    }

    [Fact]
    public void MissingProxy_IsUnavailableAndApplyThrowsUnavailable()
    {
        using var temp = new TempDirectory();
        var missingExe = temp.File("does-not-exist.exe");
        using var service = new HidShimMaskingService(new HidShimOptions
        {
            ExecutablePath = missingExe,
            ConfigDirectory = temp.Path
        });

        Assert.False(service.IsAvailable);
        Assert.Null(service.ProxyPath);
        Assert.Equal(Path.Combine(temp.Path, "rules.json"), service.ConfigPath);
        Assert.Empty(service.Rules);

        var exception = Assert.Throws<HidMaskingUnavailableException>(() => service.Apply());
        Assert.Contains("hidshim", exception.Message, StringComparison.OrdinalIgnoreCase);

        // Clear still clears rules and writes an empty configuration without a proxy.
        service.SetRules(new[] { new HidMaskingRule(CurrentProcessName) });
        Assert.Single(service.Rules);
        service.Clear();
        Assert.Empty(service.Rules);
        Assert.True(File.Exists(service.ConfigPath));
    }

    [Fact]
    public void SetRules_NormalizesDeduplicatesPersistsAndRaisesChanged()
    {
        using var temp = new TempDirectory();
        var missingExe = temp.File("does-not-exist.exe");
        var processName = CurrentProcessName;
        var changed = 0;
        using var service = new HidShimMaskingService(new HidShimOptions
        {
            ExecutablePath = missingExe,
            ConfigDirectory = temp.Path
        });
        service.RulesChanged += (sender, _) =>
        {
            Assert.Same(service, sender);
            changed++;
        };

        service.SetRules(new[]
        {
            new HidMaskingRule($@"C:\Games\{processName}.exe", "  HID\\VID_1234  ", HideKeyboards: true, HideMice: false),
            new HidMaskingRule($@"D:\Other\{processName}.EXE", "HID\\VID_1234", HideKeyboards: true, HideMice: false),
            new HidMaskingRule("never-running-process-xyz.exe")
        });

        Assert.Equal(1, changed);
        Assert.Equal(2, service.Rules.Count);
        Assert.Equal(processName, service.Rules[0].ProcessName);
        Assert.Equal(@"HID\VID_1234", service.Rules[0].DeviceInstanceId);
        Assert.False(service.Rules[0].HideMice);
        Assert.Equal("never-running-process-xyz", service.Rules[1].ProcessName);

        var targets = service.FindTargetProcessIds();
        Assert.Contains(Environment.ProcessId, targets);
        Assert.All(targets, id => Assert.True(id > 0));

        using (var document = JsonDocument.Parse(File.ReadAllText(service.ConfigPath)))
        {
            var root = document.RootElement;
            Assert.Equal("Bread", root.GetProperty("generatedBy").GetString());
            Assert.True(root.TryGetProperty("updatedUtc", out _));
            var rules = root.GetProperty("rules");
            Assert.Equal(2, rules.GetArrayLength());
            Assert.Equal(processName, rules[0].GetProperty("processName").GetString());
            Assert.Equal(@"HID\VID_1234", rules[0].GetProperty("deviceInstanceId").GetString());
            Assert.True(rules[0].GetProperty("hideKeyboards").GetBoolean());
            Assert.False(rules[0].GetProperty("hideMice").GetBoolean());

            var persistedTargets = root.GetProperty("targets");
            Assert.Contains(
                persistedTargets.EnumerateArray(),
                target => target.GetProperty("processId").GetInt32() == Environment.ProcessId
                    && string.Equals(target.GetProperty("processName").GetString(), processName, StringComparison.OrdinalIgnoreCase));
        }

        // A new instance loads the persisted rules from the configuration directory.
        using var reloaded = new HidShimMaskingService(new HidShimOptions
        {
            ExecutablePath = missingExe,
            ConfigDirectory = temp.Path
        });
        Assert.Equal(service.Rules, reloaded.Rules);
    }

    [Fact]
    public void SetRules_RejectsInvalidRulesWithoutChangingExistingRules()
    {
        using var temp = new TempDirectory();
        using var service = new HidShimMaskingService(new HidShimOptions
        {
            ExecutablePath = temp.File("missing.exe"),
            ConfigDirectory = temp.Path
        });

        service.SetRules(new[] { new HidMaskingRule(CurrentProcessName) });
        var original = Assert.Single(service.Rules);
        var changed = 0;
        service.RulesChanged += (_, _) => changed++;

        Assert.Throws<ArgumentNullException>(() => service.SetRules(null!));
        Assert.Throws<ArgumentNullException>(() => service.SetRules(new HidMaskingRule[] { null! }));
        Assert.Throws<ArgumentException>(() => service.SetRules(new[]
        {
            new HidMaskingRule(CurrentProcessName, HideKeyboards: false, HideMice: false)
        }));
        Assert.Throws<ArgumentException>(() => service.SetRules(new[] { new HidMaskingRule("  ") }));

        Assert.Equal(0, changed);
        Assert.Equal(original, Assert.Single(service.Rules));
    }

    [Fact]
    public void ApplyAndClear_InvokeConfiguredProxyWithArgumentsAndConfigPath()
    {
        using var temp = new TempDirectory();
        using var service = new HidShimMaskingService(new HidShimOptions
        {
            ExecutablePath = CmdPath,
            ConfigDirectory = temp.Path,
            ApplyArguments = "/c echo applied {config} && exit 0",
            ClearArguments = "/c echo cleared {configDir} && exit 0",
            CommandTimeout = TimeSpan.FromSeconds(10)
        });

        Assert.True(service.IsAvailable);
        Assert.Equal(CmdPath, service.ProxyPath);

        service.SetRules(new[] { new HidMaskingRule(CurrentProcessName, HideMice: false) });

        var result = service.Apply();
        Assert.True(result.Applied);
        Assert.Equal(service.ConfigPath, result.ConfigPath);
        Assert.Contains(Environment.ProcessId, result.TargetProcessIds);
        Assert.NotNull(result.Message);
        Assert.Contains("applied", result.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(service.ConfigPath, result.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(service.ConfigPath));

        var cleared = 0;
        service.RulesChanged += (_, _) => cleared++;
        service.Clear();
        Assert.Empty(service.Rules);
        Assert.Equal(1, cleared);
        Assert.Empty(service.FindTargetProcessIds());

        using var document = JsonDocument.Parse(File.ReadAllText(service.ConfigPath));
        Assert.Empty(document.RootElement.GetProperty("rules").EnumerateArray());
        Assert.Empty(document.RootElement.GetProperty("targets").EnumerateArray());
    }

    [Fact]
    public void Apply_NonZeroExitCode_ThrowsHidMaskingExceptionWithProxyError()
    {
        using var temp = new TempDirectory();
        using var service = new HidShimMaskingService(new HidShimOptions
        {
            ExecutablePath = CmdPath,
            ConfigDirectory = temp.Path,
            ApplyArguments = "/c echo proxy boom 1>&2 & exit 3",
            ClearArguments = "/c exit 0"
        });

        var exception = Assert.Throws<HidMaskingException>(() => service.Apply());

        Assert.IsNotType<HidMaskingUnavailableException>(exception);
        Assert.Contains("exit code 3", exception.Message);
        Assert.Contains("proxy boom", exception.Message);
        Assert.True(File.Exists(service.ConfigPath));
    }

    [Fact]
    public void Clear_NonZeroExitCode_IsSwallowedAndRulesStillCleared()
    {
        using var temp = new TempDirectory();
        using var service = new HidShimMaskingService(new HidShimOptions
        {
            ExecutablePath = CmdPath,
            ConfigDirectory = temp.Path,
            ApplyArguments = "/c exit 0",
            ClearArguments = "/c exit 4"
        });

        service.SetRules(new[] { new HidMaskingRule(CurrentProcessName) });
        Assert.NotNull(service.Apply());

        service.Clear();

        Assert.Empty(service.Rules);
        Assert.False(service.IsAvailable && service.Rules.Count > 0);
    }

    [Fact]
    public void ProxyTimeout_ThrowsHidMaskingException()
    {
        using var temp = new TempDirectory();
        using var service = new HidShimMaskingService(new HidShimOptions
        {
            ExecutablePath = CmdPath,
            ConfigDirectory = temp.Path,
            ApplyArguments = "/c ping -n 8 127.0.0.1 >nul",
            ClearArguments = "/c exit 0",
            CommandTimeout = TimeSpan.FromMilliseconds(150)
        });

        var exception = Assert.Throws<HidMaskingException>(() => service.Apply());
        Assert.Contains("did not finish", exception.Message);
    }

    [Fact]
    public void Dispose_RejectsMutationsAndApplyButClearIsNoOp()
    {
        using var temp = new TempDirectory();
        var service = new HidShimMaskingService(new HidShimOptions
        {
            ExecutablePath = temp.File("missing.exe"),
            ConfigDirectory = temp.Path
        });

        service.Dispose();
        service.Dispose();

        Assert.Throws<ObjectDisposedException>(() => service.SetRules(Array.Empty<HidMaskingRule>()));
        Assert.Throws<ObjectDisposedException>(() => service.Apply());
        service.Clear();
        Assert.Empty(service.Rules);
    }

    [Fact]
    public void Dispose_ClearsRulesAndConfigWhenRulesRemain()
    {
        using var temp = new TempDirectory();
        var configPath = Path.Combine(temp.Path, "rules.json");
        var service = new HidShimMaskingService(new HidShimOptions
        {
            ExecutablePath = temp.File("missing.exe"),
            ConfigDirectory = temp.Path
        });

        service.SetRules(new[] { new HidMaskingRule(CurrentProcessName) });
        Assert.Single(service.Rules);

        service.Dispose();
        service.Dispose();

        Assert.Empty(service.Rules);
        using (var document = JsonDocument.Parse(File.ReadAllText(configPath)))
        {
            Assert.Empty(document.RootElement.GetProperty("rules").EnumerateArray());
            Assert.Empty(document.RootElement.GetProperty("targets").EnumerateArray());
        }

        using var reloaded = new HidShimMaskingService(new HidShimOptions
        {
            ExecutablePath = temp.File("missing.exe"),
            ConfigDirectory = temp.Path
        });
        Assert.Empty(reloaded.Rules);
    }

    [Fact]
    public void InvalidProxyExecutable_FailsGracefullyOnApplyClearAndDispose()
    {
        using var temp = new TempDirectory();
        var fakeProxy = temp.File("hidshim.exe");
        File.WriteAllText(fakeProxy, "this is not a Windows executable");
        var configPath = Path.Combine(temp.Path, "rules.json");

        var service = new HidShimMaskingService(new HidShimOptions
        {
            ExecutablePath = fakeProxy,
            ConfigDirectory = temp.Path,
            ApplyArguments = "/c exit 0",
            ClearArguments = "/c exit 0"
        });
        Assert.True(service.IsAvailable);
        Assert.Equal(fakeProxy, service.ProxyPath);

        service.SetRules(new[] { new HidMaskingRule(CurrentProcessName) });

        var exception = Assert.Throws<HidMaskingUnavailableException>(() => service.Apply());
        Assert.Contains("could not be started", exception.Message);

        // Clear and Dispose must not throw when the proxy cannot be started.
        service.Clear();
        Assert.Empty(service.Rules);

        service.SetRules(new[] { new HidMaskingRule(CurrentProcessName) });
        service.Dispose();
        Assert.Empty(service.Rules);

        using var document = JsonDocument.Parse(File.ReadAllText(configPath));
        Assert.Empty(document.RootElement.GetProperty("rules").EnumerateArray());
        Assert.Empty(document.RootElement.GetProperty("targets").EnumerateArray());
    }

    [Fact]
    public void FindRunningProcessSuggestions_UsesInjectedProviderAndIsEmptyByDefault()
    {
        using var temp = new TempDirectory();
        var candidates = new[]
        {
            new HidShimProcessCandidate(1234, "game", "Game Window", @"C:\Games\game.exe"),
            new HidShimProcessCandidate(2345, "launcher"),
        };
        using (var service = new HidShimMaskingService(new HidShimOptions
        {
            ExecutablePath = temp.File("missing.exe"),
            ConfigDirectory = temp.Path,
            ProcessCandidates = () => candidates,
        }))
        {
            Assert.Equal(candidates, service.FindRunningProcessSuggestions());
        }

        using (var service = new HidShimMaskingService(new HidShimOptions
        {
            ExecutablePath = temp.File("missing.exe"),
            ConfigDirectory = temp.Path,
        }))
        {
            Assert.NotNull(service.FindRunningProcessSuggestions());
        }
    }

    [Fact]
    public void UnreadablePersistedFile_IsIgnoredOnConstruction()
    {
        using var temp = new TempDirectory();
        var configPath = Path.Combine(temp.Path, "rules.json");
        File.WriteAllText(configPath, "{ not valid json", Encoding.UTF8);

        using var service = new HidShimMaskingService(new HidShimOptions
        {
            ExecutablePath = temp.File("missing.exe"),
            ConfigDirectory = temp.Path
        });

        Assert.Empty(service.Rules);
    }
}
