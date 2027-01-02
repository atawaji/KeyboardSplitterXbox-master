namespace Bread.Desktop.ViewModels;

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Bread.Application;
using Bread.Core.Common;
using Bread.Core.Domain;
using Bread.Core.Input;
using Bread.Core.Testing;
using Bread.Desktop.Commands;

/// <summary>One raw/normalized axis readout row for the controller tester.</summary>
public sealed record ControllerTestAxisRow(string Axis, string Raw, string Normalized);

/// <summary>One virtual output readout row.</summary>
public sealed record ControllerTestVirtualOutputRow(string Control, string Value);

/// <summary>One active physical input row.</summary>
public sealed record ControllerTestPhysicalInputRow(string Label, string InputId, string Device, string Value);

/// <summary>One physical-versus-virtual comparison row.</summary>
public sealed record ControllerTestComparisonItem(
    string ControlId,
    string Label,
    string VirtualValue,
    string PhysicalInputs,
    bool HasPhysicalAttribution);

/// <summary>One physical-input attribution row.</summary>
public sealed record ControllerTestAttributionItem(
    string VirtualControl,
    string PhysicalInput,
    string PhysicalInputId,
    string Source,
    string SourceId,
    string DeviceKey);

/// <summary>
/// Controller Testing Studio view model. Polls the host's <see cref="ControllerTestStudio"/>
/// for per-slot frames, drives the shared 3D controller visual (live highlighting and
/// click-to-select), exposes raw/normalized axis readouts, physical-versus-virtual comparison
/// and attribution tables, and owns in-memory recording, simulation-only replay and report
/// export. Nothing here writes to a virtual controller.
/// </summary>
public sealed class ControllerTestingViewModel : ObservableObject, IControllerVisualSource, IDisposable
{
    private const string NoControlTitle = "No control selected";
    private const string NoControlHint = "Click a control on the model to inspect it.";

    private readonly BreadHost _host;
    private readonly StatusReporter _setStatus;
    private readonly Action<Action> _dispatch;
    private readonly Func<long> _nowTicks;
    private readonly VisualLayoutRegistry _layoutRegistry = CreateLayoutRegistry();

    private bool _disposed;
    private uint _selectedSlotNumber;
    private ControllerTestFrame? _displayFrame;
    private ControllerTestSlotSnapshot? _latestSnapshot;
    private ControllerLayoutDefinition? _selectedControllerLayout;
    private VisualControlState? _selectedControl;
    private SimulatedReplayPlayer? _replayPlayer;
    private string _lastRecordingSummaryText = "No recording captured.";
    private bool _lastRecordingSummaryDirty = true;

    private bool _isRecording;
    private bool _hasRecording;
    private bool _isSimulated;
    private bool _hasSelectedControl;
    private bool _hasPhysicalInputs;
    private bool _hasComparisonRows;
    private bool _hasAttributionRows;

    private string _controllerName = "—";
    private string _controllerIdentity = "—";
    private string _layoutName = XboxControllerLayout.DisplayName;
    private string _connectionStatusText = "No controller frame yet.";
    private string _updateRateText = "0.0 Hz";
    private string _recordingStatusText = "No recording captured.";
    private string _replayStatusText = "Replay is simulation only and never writes to a virtual controller.";
    private string _virtualMaskSummary = "Buttons 0x00000000 · D-pad 0x00000000";
    private string _selectedControlTitle = NoControlTitle;
    private string _selectedControlStateText = NoControlHint;
    private string _selectedControlAttributionText = string.Empty;
    private string _jsonExportPath = DefaultExportPath(".json");
    private string _markdownExportPath = DefaultExportPath(".md");

    public ControllerTestingViewModel(
        BreadHost host,
        StatusReporter setStatus,
        Action<Action>? dispatch = null,
        Func<long>? nowTicks = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _setStatus = setStatus ?? throw new ArgumentNullException(nameof(setStatus));
        _dispatch = dispatch ?? (action => action());
        _nowTicks = nowTicks ?? (() => Stopwatch.GetTimestamp());

        StartRecordingCommand = new RelayCommand(
            StartRecording,
            () => !_disposed && !IsRecording && !IsSimulated && SelectedSlotNumber != 0);
        StopRecordingCommand = new RelayCommand(StopRecording, () => !_disposed && IsRecording);
        CancelRecordingCommand = new RelayCommand(CancelRecording, () => !_disposed && IsRecording);
        ClearRecordingCommand = new RelayCommand(
            ClearRecording,
            () => !_disposed && HasRecording && !IsRecording && !IsSimulated);
        StartReplayCommand = new RelayCommand(
            StartReplay,
            () => !_disposed && HasRecording && !IsSimulated);
        StopReplayCommand = new RelayCommand(StopReplay, () => !_disposed && IsSimulated);
        ExportJsonCommand = new RelayCommand(ExportJson, () => !_disposed);
        ExportMarkdownCommand = new RelayCommand(ExportMarkdown, () => !_disposed);

        _selectedControllerLayout = _layoutRegistry.GetControllerLayout(XboxControllerLayout.LayoutId);
        RebuildControlStates();
        RefreshNow();
    }

    public ObservableCollection<uint> SlotNumbers { get; } = new();

    public ObservableCollection<ControllerTestAxisRow> AxisRows { get; } = new();

    public ObservableCollection<ControllerTestVirtualOutputRow> VirtualOutputRows { get; } = new();

    public ObservableCollection<ControllerTestPhysicalInputRow> PhysicalInputRows { get; } = new();

    public ObservableCollection<ControllerTestComparisonItem> ComparisonRows { get; } = new();

    public ObservableCollection<ControllerTestAttributionItem> AttributionRows { get; } = new();

    public ObservableCollection<VisualControlState> ControlStates { get; } = new();

    public RelayCommand StartRecordingCommand { get; }

    public RelayCommand StopRecordingCommand { get; }

    public RelayCommand CancelRecordingCommand { get; }

    public RelayCommand ClearRecordingCommand { get; }

    public RelayCommand StartReplayCommand { get; }

    public RelayCommand StopReplayCommand { get; }

    public RelayCommand ExportJsonCommand { get; }

    public RelayCommand ExportMarkdownCommand { get; }

    public uint SelectedSlotNumber
    {
        get => _selectedSlotNumber;
        set
        {
            if (_disposed || _selectedSlotNumber == value)
            {
                return;
            }

            _selectedSlotNumber = value;
            OnPropertyChanged();
            StopReplayInternal();
            RefreshNow();
        }
    }

    public ControllerLayoutDefinition? SelectedControllerLayout => _selectedControllerLayout;

    public VisualControlState? SelectedControl => _selectedControl;

    public bool IsSimulated
    {
        get => _isSimulated;
        private set
        {
            if (SetProperty(ref _isSimulated, value))
            {
                OnPropertyChanged(nameof(ModeBadgeText));
                OnPropertyChanged(nameof(FrameSourceText));
                RaiseCommandStates();
            }
        }
    }

    public string ModeBadgeText => IsSimulated ? "SIMULATED REPLAY" : "LIVE";

    public string FrameSourceText => IsSimulated
        ? "Showing a simulated replay frame for display only — no virtual controller output."
        : "Showing live virtual controller output.";

    public string ControllerName
    {
        get => _controllerName;
        private set => SetProperty(ref _controllerName, value);
    }

    public string ControllerIdentity
    {
        get => _controllerIdentity;
        private set => SetProperty(ref _controllerIdentity, value);
    }

    public string LayoutName
    {
        get => _layoutName;
        private set => SetProperty(ref _layoutName, value);
    }

    public string ConnectionStatusText
    {
        get => _connectionStatusText;
        private set => SetProperty(ref _connectionStatusText, value);
    }

    public string UpdateRateText
    {
        get => _updateRateText;
        private set => SetProperty(ref _updateRateText, value);
    }

    public string VirtualMaskSummary
    {
        get => _virtualMaskSummary;
        private set => SetProperty(ref _virtualMaskSummary, value);
    }

    public bool IsRecording
    {
        get => _isRecording;
        private set
        {
            if (SetProperty(ref _isRecording, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public bool HasRecording
    {
        get => _hasRecording;
        private set
        {
            if (SetProperty(ref _hasRecording, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public string RecordingStatusText
    {
        get => _recordingStatusText;
        private set => SetProperty(ref _recordingStatusText, value);
    }

    public string ReplayStatusText
    {
        get => _replayStatusText;
        private set => SetProperty(ref _replayStatusText, value);
    }

    public bool HasSelectedControl
    {
        get => _hasSelectedControl;
        private set => SetProperty(ref _hasSelectedControl, value);
    }

    public bool HasPhysicalInputs
    {
        get => _hasPhysicalInputs;
        private set => SetProperty(ref _hasPhysicalInputs, value);
    }

    public bool HasComparisonRows
    {
        get => _hasComparisonRows;
        private set => SetProperty(ref _hasComparisonRows, value);
    }

    public bool HasAttributionRows
    {
        get => _hasAttributionRows;
        private set => SetProperty(ref _hasAttributionRows, value);
    }

    public string SelectedControlTitle
    {
        get => _selectedControlTitle;
        private set => SetProperty(ref _selectedControlTitle, value);
    }

    public string SelectedControlStateText
    {
        get => _selectedControlStateText;
        private set => SetProperty(ref _selectedControlStateText, value);
    }

    public string SelectedControlAttributionText
    {
        get => _selectedControlAttributionText;
        private set => SetProperty(ref _selectedControlAttributionText, value);
    }

    public string JsonExportPath
    {
        get => _jsonExportPath;
        set => SetProperty(ref _jsonExportPath, value ?? string.Empty);
    }

    public string MarkdownExportPath
    {
        get => _markdownExportPath;
        set => SetProperty(ref _markdownExportPath, value ?? string.Empty);
    }

    /// <summary>
    /// Polls the host testing studio for the latest per-slot frames and update rates and
    /// refreshes every readout. While a simulated replay is active the display keeps the
    /// simulated frame; live state is still refreshed underneath and shown again on stop.
    /// </summary>
    public void RefreshNow()
    {
        if (_disposed)
        {
            return;
        }

        var studio = _host.ControllerTesting;
        var now = _nowTicks();
        var snapshots = studio.GetSnapshots(now);

        var numbers = _host.EmulationManager.Slots.Select(slot => slot.SlotNumber).ToList();
        foreach (var snapshot in snapshots)
        {
            if (!numbers.Contains(snapshot.SlotNumber))
            {
                numbers.Add(snapshot.SlotNumber);
            }
        }

        numbers.Sort();
        SyncSlotNumbers(numbers);

        if (numbers.Count == 0)
        {
            if (_selectedSlotNumber != 0)
            {
                _selectedSlotNumber = 0;
                OnPropertyChanged(nameof(SelectedSlotNumber));
                StopReplayInternal();
            }
        }
        else if (!numbers.Contains(_selectedSlotNumber))
        {
            _selectedSlotNumber = numbers[0];
            OnPropertyChanged(nameof(SelectedSlotNumber));
            StopReplayInternal();
        }

        _latestSnapshot = _selectedSlotNumber == 0
            ? null
            : snapshots.FirstOrDefault(snapshot => snapshot.SlotNumber == _selectedSlotNumber);
        var liveFrame = _latestSnapshot?.Frame;

        SyncRecordingState(studio);

        if (IsSimulated && _replayPlayer is not null)
        {
            _displayFrame = _replayPlayer.Sample() ?? _displayFrame;
            UpdateReplayStatusText();
        }
        else
        {
            _displayFrame = liveFrame;
        }

        UpdateDisplay();
    }

    /// <summary>Advances an active simulated replay and refreshes the displayed frame.</summary>
    public void AdvanceReplay(double deltaMs)
    {
        if (_disposed || !IsSimulated || _replayPlayer is null || !_replayPlayer.IsPlaying)
        {
            return;
        }

        _replayPlayer.Advance(deltaMs);
        _displayFrame = _replayPlayer.Sample() ?? _displayFrame;
        UpdateReplayStatusText();
        UpdateDisplay();
    }

    public void SelectControl(string controlId)
    {
        if (string.IsNullOrEmpty(controlId))
        {
            return;
        }

        var match = ControlStates.FirstOrDefault(state =>
            string.Equals(state.ControlId, controlId, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            SetSelectedControl(match);
        }
    }

    public void ClearSelection() => SetSelectedControl(null);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _replayPlayer?.Stop();
        _replayPlayer = null;
        RaiseCommandStates();
        GC.SuppressFinalize(this);
    }

    private static VisualLayoutRegistry CreateLayoutRegistry()
    {
        var registry = new VisualLayoutRegistry();
        registry.Register(XboxControllerLayout.Create());
        registry.Register(DualSenseControllerLayout.Create());
        return registry;
    }

    private static string DefaultExportPath(string extension)
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(documents))
        {
            documents = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }

        return Path.Combine(documents, "bread-controller-test-report" + extension);
    }

    private void ReportStatus(string message, bool isError = false) =>
        _dispatch(() => _setStatus(message, isError));

    private void RaiseCommandStates()
    {
        StartRecordingCommand.RaiseCanExecuteChanged();
        StopRecordingCommand.RaiseCanExecuteChanged();
        CancelRecordingCommand.RaiseCanExecuteChanged();
        ClearRecordingCommand.RaiseCanExecuteChanged();
        StartReplayCommand.RaiseCanExecuteChanged();
        StopReplayCommand.RaiseCanExecuteChanged();
        ExportJsonCommand.RaiseCanExecuteChanged();
        ExportMarkdownCommand.RaiseCanExecuteChanged();
    }

    private void SyncSlotNumbers(IReadOnlyList<uint> numbers)
    {
        if (SlotNumbers.Count == numbers.Count)
        {
            var same = true;
            for (var index = 0; index < numbers.Count; index++)
            {
                if (SlotNumbers[index] != numbers[index])
                {
                    same = false;
                    break;
                }
            }

            if (same)
            {
                return;
            }
        }

        SlotNumbers.Clear();
        foreach (var number in numbers)
        {
            SlotNumbers.Add(number);
        }
    }

    private void SyncRecordingState(ControllerTestStudio studio)
    {
        var recordingNow = studio.IsRecording;
        var hasNow = studio.HasRecording;
        var recordingEnded = IsRecording && !recordingNow;
        var hasChanged = HasRecording != hasNow;

        if (recordingNow)
        {
            _lastRecordingSummaryDirty = true;
            RecordingStatusText = $"Recording slot {studio.RecordingSlot}: {studio.RecordingEventCount} events"
                + (studio.RecordingTruncated ? " (truncated)" : string.Empty);
        }
        else
        {
            if (recordingEnded || hasChanged || _lastRecordingSummaryDirty)
            {
                _lastRecordingSummaryText = BuildLastRecordingSummary(studio);
                _lastRecordingSummaryDirty = false;
            }

            RecordingStatusText = hasNow ? _lastRecordingSummaryText : "No recording captured.";
        }

        IsRecording = recordingNow;
        HasRecording = hasNow;
    }

    private static string BuildLastRecordingSummary(ControllerTestStudio studio)
    {
        var last = studio.LastRecording;
        if (last is null || last.Events.Count == 0)
        {
            return "No recording captured.";
        }

        return $"Last recording: slot {last.SlotNumber}, {last.Events.Count} events, "
            + $"{last.DurationMs.ToString("0.0", CultureInfo.InvariantCulture)} ms"
            + (last.IsTruncated ? " (truncated)" : string.Empty);
    }

    private void StartRecording()
    {
        if (_disposed)
        {
            return;
        }

        var slot = SelectedSlotNumber;
        if (slot == 0)
        {
            ReportStatus("Select a controller slot before recording.", true);
            return;
        }

        if (!_host.ControllerTesting.StartRecording(slot, _nowTicks()))
        {
            ReportStatus("A controller test recording is already in progress.", true);
            return;
        }

        _lastRecordingSummaryDirty = true;
        ReportStatus($"Recording slot {slot} (in-memory; replay is simulation only).");
        RefreshNow();
    }

    private void StopRecording()
    {
        var recording = _host.ControllerTesting.StopRecording();
        _lastRecordingSummaryDirty = true;
        if (recording is null)
        {
            ReportStatus("No controller test recording is in progress.", true);
        }
        else
        {
            var suffix = recording.IsTruncated ? " (truncated at the in-memory cap)" : string.Empty;
            ReportStatus(
                $"Recorded {recording.Events.Count} frame(s) over "
                + $"{recording.DurationMs.ToString("0.0", CultureInfo.InvariantCulture)} ms for slot {recording.SlotNumber}{suffix}.");
        }

        RefreshNow();
    }

    private void CancelRecording()
    {
        _host.ControllerTesting.CancelRecording();
        ReportStatus("Controller test recording cancelled.");
        RefreshNow();
    }

    private void ClearRecording()
    {
        _host.ControllerTesting.ClearLastRecording();
        _lastRecordingSummaryText = "No recording captured.";
        _lastRecordingSummaryDirty = true;
        ReportStatus("Last controller test recording cleared.");
        RefreshNow();
    }

    private void StartReplay()
    {
        if (_disposed || IsSimulated)
        {
            return;
        }

        var recording = _host.ControllerTesting.LastRecording;
        if (recording is null || recording.Events.Count == 0)
        {
            ReportStatus("No controller test recording is available to replay.", true);
            return;
        }

        if (SlotNumbers.Contains(recording.SlotNumber) && _selectedSlotNumber != recording.SlotNumber)
        {
            _selectedSlotNumber = recording.SlotNumber;
            OnPropertyChanged(nameof(SelectedSlotNumber));
        }

        var player = new SimulatedReplayPlayer(recording);
        player.Start();
        _replayPlayer = player;
        IsSimulated = true;
        _displayFrame = player.Sample() ?? _displayFrame;
        UpdateReplayStatusText();
        ReportStatus(
            $"Simulated replay of slot {recording.SlotNumber} started — display only, no virtual controller output.");
        RefreshNow();
    }

    private void StopReplay()
    {
        if (!IsSimulated)
        {
            return;
        }

        StopReplayInternal();
        ReportStatus("Simulated replay stopped; showing live controller frames.");
        RefreshNow();
    }

    private void StopReplayInternal()
    {
        _replayPlayer?.Stop();
        _replayPlayer = null;
        if (IsSimulated)
        {
            IsSimulated = false;
            UpdateReplayStatusText();
        }
    }

    private void UpdateReplayStatusText()
    {
        if (!IsSimulated || _replayPlayer is null)
        {
            ReplayStatusText = "Replay is simulation only and never writes to a virtual controller.";
            return;
        }

        var complete = _replayPlayer.IsComplete || !_replayPlayer.IsPlaying;
        ReplayStatusText =
            $"Simulated replay {_replayPlayer.PositionMs.ToString("0", CultureInfo.InvariantCulture)} / "
            + $"{_replayPlayer.DurationMs.ToString("0", CultureInfo.InvariantCulture)} ms"
            + (complete ? " (complete)" : string.Empty)
            + " — display only.";
    }

    private void ExportJson() => ExportReport(markdown: false);

    private void ExportMarkdown() => ExportReport(markdown: true);

    private void ExportReport(bool markdown)
    {
        if (_disposed)
        {
            return;
        }

        var path = (markdown ? MarkdownExportPath : JsonExportPath).Trim();
        if (path.Length == 0)
        {
            ReportStatus("Choose an export path for the controller test report.", true);
            return;
        }

        var now = _nowTicks();
        var reports = new List<ControllerTestSlotReport>();
        foreach (var snapshot in _host.ControllerTesting.GetSnapshots(now))
        {
            if (snapshot.Frame is not null)
            {
                reports.Add(ControllerTestReportExporter.BuildSlotReport(snapshot.Frame, snapshot.UpdateRateHz));
            }
        }

        if (reports.Count == 0 && _displayFrame is not null)
        {
            reports.Add(ControllerTestReportExporter.BuildSlotReport(
                _displayFrame,
                _latestSnapshot?.UpdateRateHz ?? 0));
        }

        if (reports.Count == 0)
        {
            ReportStatus("No controller test frames are available to export.", true);
            return;
        }

        var recording = _host.ControllerTesting.LastRecording;
        var generatedAt = DateTimeOffset.Now;
        try
        {
            if (markdown)
            {
                ControllerTestReportExporter.ExportMarkdown(path, reports, recording, generatedAt);
            }
            else
            {
                ControllerTestReportExporter.ExportJson(path, reports, recording, generatedAt);
            }
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            ReportStatus($"Exporting controller test report failed: {exception.Message}", true);
            return;
        }

        ReportStatus($"Controller test report exported to {path}");
    }

    private void UpdateDisplay()
    {
        var frame = _displayFrame;
        var state = frame?.Virtual ?? ControllerVirtualState.Neutral;

        var layoutId = frame?.ControllerLayoutId;
        if (!string.IsNullOrWhiteSpace(layoutId)
            && !string.Equals(_selectedControllerLayout?.LayoutId, layoutId, StringComparison.OrdinalIgnoreCase))
        {
            var layout = _layoutRegistry.GetControllerLayout(layoutId)
                ?? _layoutRegistry.GetControllerLayout(XboxControllerLayout.LayoutId);
            SetControllerLayout(layout);
        }

        ApplyVirtualState(state);

        ControllerName = frame?.ControllerName ?? "—";
        ControllerIdentity = frame?.ControllerIdentity ?? "—";
        LayoutName = frame?.ControllerLayoutName ?? _selectedControllerLayout?.DisplayName ?? XboxControllerLayout.DisplayName;
        ConnectionStatusText = frame is null
            ? "No frame published for this slot yet."
            : !frame.IsEmulationStarted
                ? "Emulation stopped — virtual controller disconnected."
                : frame.IsVirtualControllerConnected
                    ? "Emulation running — virtual controller connected."
                    : "Emulation running — virtual controller not connected.";
        UpdateRateText = $"{(_latestSnapshot?.UpdateRateHz ?? 0).ToString("0.0", CultureInfo.InvariantCulture)} Hz";
        VirtualMaskSummary = frame is null
            ? "Buttons 0x00000000 · D-pad 0x00000000"
            : $"Buttons 0x{state.ButtonsMask:X8} · D-pad 0x{state.DpadMask:X8}";

        var hasFrame = frame is not null;
        SyncRows(AxisRows, BuildAxisRows(hasFrame, state));
        SyncRows(VirtualOutputRows, BuildVirtualOutputRows(hasFrame, state));

        var physicalRows = hasFrame
            ? frame!.Physical.Inputs
                .Select(input => new ControllerTestPhysicalInputRow(
                    input.DisplayName,
                    input.InputId,
                    string.IsNullOrWhiteSpace(input.DeviceId) ? "—" : input.DeviceId,
                    input.IsAnalog
                        ? input.AnalogValue.ToString("0.000", CultureInfo.InvariantCulture)
                        : input.IsPressed ? "Pressed" : "Released"))
                .ToList()
            : new List<ControllerTestPhysicalInputRow>();
        SyncRows(PhysicalInputRows, physicalRows);
        HasPhysicalInputs = PhysicalInputRows.Count > 0;

        var attributionRows = hasFrame
            ? frame!.Attribution
                .Select(item => new ControllerTestAttributionItem(
                    string.IsNullOrWhiteSpace(item.VirtualControlLabel)
                        ? ControllerTestFormatting.DescribeVirtualControl(item.VirtualControlId)
                        : item.VirtualControlLabel,
                    item.PhysicalInputLabel,
                    item.PhysicalInputId,
                    item.Source,
                    item.SourceId,
                    string.IsNullOrWhiteSpace(item.DeviceKey) ? "—" : item.DeviceKey))
                .ToList()
            : new List<ControllerTestAttributionItem>();
        SyncRows(AttributionRows, attributionRows);
        HasAttributionRows = AttributionRows.Count > 0;

        var comparisonRows = hasFrame
            ? ControllerTestComparison.Build(frame!)
                .Select(row => new ControllerTestComparisonItem(
                    row.VirtualControlId,
                    row.Label,
                    row.VirtualValue,
                    row.PhysicalInputs,
                    row.HasPhysicalAttribution))
                .ToList()
            : new List<ControllerTestComparisonItem>();
        SyncRows(ComparisonRows, comparisonRows);
        HasComparisonRows = ComparisonRows.Count > 0;

        RefreshSelectedControlDetail();
    }

    private static List<ControllerTestAxisRow> BuildAxisRows(bool hasFrame, ControllerVirtualState state)
    {
        string Raw(short value) => hasFrame ? value.ToString(CultureInfo.InvariantCulture) : "—";
        string Normalized(double value) => hasFrame ? value.ToString("0.000", CultureInfo.InvariantCulture) : "—";
        string TriggerRaw(byte value) => hasFrame ? $"{value}/255" : "—";

        return new List<ControllerTestAxisRow>
        {
            new("Left Stick X", Raw(state.LeftStickX), Normalized(state.NormalizedLeftStickX)),
            new("Left Stick Y", Raw(state.LeftStickY), Normalized(state.NormalizedLeftStickY)),
            new("Right Stick X", Raw(state.RightStickX), Normalized(state.NormalizedRightStickX)),
            new("Right Stick Y", Raw(state.RightStickY), Normalized(state.NormalizedRightStickY)),
            new("Left Trigger", TriggerRaw(state.LeftTrigger), Normalized(state.NormalizedLeftTrigger)),
            new("Right Trigger", TriggerRaw(state.RightTrigger), Normalized(state.NormalizedRightTrigger)),
        };
    }

    private static List<ControllerTestVirtualOutputRow> BuildVirtualOutputRows(bool hasFrame, ControllerVirtualState state)
    {
        string TriggerText(byte value, double normalized) => hasFrame
            ? $"{value}/255 ({normalized.ToString("0.000", CultureInfo.InvariantCulture)})"
            : "—";
        string StickText(short x, short y, double nx, double ny) => hasFrame
            ? $"X={x.ToString(CultureInfo.InvariantCulture)} ({nx.ToString("0.000", CultureInfo.InvariantCulture)}), "
              + $"Y={y.ToString(CultureInfo.InvariantCulture)} ({ny.ToString("0.000", CultureInfo.InvariantCulture)})"
            : "—";

        return new List<ControllerTestVirtualOutputRow>
        {
            new("Buttons", hasFrame ? DescribeButtons(state) : "—"),
            new("D-pad", hasFrame ? DescribeDpad(state) : "—"),
            new("Left trigger", TriggerText(state.LeftTrigger, state.NormalizedLeftTrigger)),
            new("Right trigger", TriggerText(state.RightTrigger, state.NormalizedRightTrigger)),
            new("Left stick", StickText(state.LeftStickX, state.LeftStickY, state.NormalizedLeftStickX, state.NormalizedLeftStickY)),
            new("Right stick", StickText(state.RightStickX, state.RightStickY, state.NormalizedRightStickX, state.NormalizedRightStickY)),
        };
    }

    private static string DescribeButtons(ControllerVirtualState state)
    {
        var pressed = new List<string>();
        void Add(XboxButton button, string label)
        {
            if (state.IsButtonPressed(button))
            {
                pressed.Add(label);
            }
        }

        Add(XboxButton.A, "A");
        Add(XboxButton.B, "B");
        Add(XboxButton.X, "X");
        Add(XboxButton.Y, "Y");
        Add(XboxButton.LeftBumper, "LB");
        Add(XboxButton.RightBumper, "RB");
        Add(XboxButton.Back, "View");
        Add(XboxButton.Start, "Menu");
        Add(XboxButton.Guide, "Guide");
        Add(XboxButton.LeftThumb, "LS");
        Add(XboxButton.RightThumb, "RS");
        return pressed.Count == 0 ? "None" : string.Join(", ", pressed);
    }

    private static string DescribeDpad(ControllerVirtualState state)
    {
        var pressed = new List<string>();
        if (state.IsDpadPressed(XboxDpadDirection.Up))
        {
            pressed.Add("Up");
        }

        if (state.IsDpadPressed(XboxDpadDirection.Down))
        {
            pressed.Add("Down");
        }

        if (state.IsDpadPressed(XboxDpadDirection.Left))
        {
            pressed.Add("Left");
        }

        if (state.IsDpadPressed(XboxDpadDirection.Right))
        {
            pressed.Add("Right");
        }

        return pressed.Count == 0 ? "Neutral" : string.Join(", ", pressed);
    }

    private static void SyncRows<T>(ObservableCollection<T> target, IReadOnlyList<T> desired)
    {
        if (target.Count == desired.Count)
        {
            var same = true;
            for (var index = 0; index < desired.Count; index++)
            {
                if (!EqualityComparer<T>.Default.Equals(target[index], desired[index]))
                {
                    same = false;
                    break;
                }
            }

            if (same)
            {
                return;
            }
        }

        target.Clear();
        foreach (var item in desired)
        {
            target.Add(item);
        }
    }

    private void SetControllerLayout(ControllerLayoutDefinition? layout)
    {
        if (layout is null || ReferenceEquals(_selectedControllerLayout, layout))
        {
            return;
        }

        var selectedSemantic = _selectedControl?.SemanticId;
        _selectedControllerLayout = layout;
        OnPropertyChanged(nameof(SelectedControllerLayout));
        RebuildControlStates();

        var match = selectedSemantic is null
            ? null
            : ControlStates.FirstOrDefault(state =>
                string.Equals(state.SemanticId, selectedSemantic, StringComparison.OrdinalIgnoreCase));
        SetSelectedControl(match);
    }

    private void RebuildControlStates()
    {
        ControlStates.Clear();
        if (_selectedControllerLayout is null)
        {
            return;
        }

        foreach (var definition in _selectedControllerLayout.Controls)
        {
            ControlStates.Add(new VisualControlState(definition));
        }

        ApplyVirtualState(_displayFrame?.Virtual ?? ControllerVirtualState.Neutral);
    }

    private void ApplyVirtualState(ControllerVirtualState state)
    {
        foreach (var control in ControlStates)
        {
            ApplyControlVirtualState(control, state);
        }
    }

    private static void ApplyControlVirtualState(VisualControlState control, ControllerVirtualState state)
    {
        switch (control.SemanticId)
        {
            case "Pad.FaceSouth":
                ApplyButton(control, state.IsButtonPressed(XboxButton.A));
                break;
            case "Pad.FaceEast":
                ApplyButton(control, state.IsButtonPressed(XboxButton.B));
                break;
            case "Pad.FaceWest":
                ApplyButton(control, state.IsButtonPressed(XboxButton.X));
                break;
            case "Pad.FaceNorth":
                ApplyButton(control, state.IsButtonPressed(XboxButton.Y));
                break;
            case "Pad.LeftShoulder":
                ApplyButton(control, state.IsButtonPressed(XboxButton.LeftBumper));
                break;
            case "Pad.RightShoulder":
                ApplyButton(control, state.IsButtonPressed(XboxButton.RightBumper));
                break;
            case "Pad.MenuBack":
                ApplyButton(control, state.IsButtonPressed(XboxButton.Back));
                break;
            case "Pad.MenuStart":
                ApplyButton(control, state.IsButtonPressed(XboxButton.Start));
                break;
            case "Pad.SystemGuide":
                ApplyButton(control, state.IsButtonPressed(XboxButton.Guide));
                break;
            case "Pad.LeftStickClick":
                ApplyButton(control, state.IsButtonPressed(XboxButton.LeftThumb));
                break;
            case "Pad.RightStickClick":
                ApplyButton(control, state.IsButtonPressed(XboxButton.RightThumb));
                break;
            case "Pad.DPadUp":
                ApplyButton(control, state.IsDpadPressed(XboxDpadDirection.Up));
                break;
            case "Pad.DPadDown":
                ApplyButton(control, state.IsDpadPressed(XboxDpadDirection.Down));
                break;
            case "Pad.DPadLeft":
                ApplyButton(control, state.IsDpadPressed(XboxDpadDirection.Left));
                break;
            case "Pad.DPadRight":
                ApplyButton(control, state.IsDpadPressed(XboxDpadDirection.Right));
                break;
            case "Pad.LeftTrigger":
                ApplyAnalog(control, state.LeftTrigger / 255.0);
                break;
            case "Pad.RightTrigger":
                ApplyAnalog(control, state.RightTrigger / 255.0);
                break;
            case "Pad.LeftStick":
                ApplyStick(control, state.NormalizedLeftStickX, state.NormalizedLeftStickY);
                break;
            case "Pad.RightStick":
                ApplyStick(control, state.NormalizedRightStickX, state.NormalizedRightStickY);
                break;
            default:
                control.AnalogValue = 0;
                control.AnalogX = 0;
                control.AnalogY = 0;
                control.IsPressed = false;
                break;
        }
    }

    private static void ApplyButton(VisualControlState control, bool pressed)
    {
        control.AnalogValue = 0;
        control.AnalogX = 0;
        control.AnalogY = 0;
        control.IsPressed = pressed;
    }

    private static void ApplyAnalog(VisualControlState control, double value)
    {
        value = Math.Clamp(value, 0.0, 1.0);
        control.AnalogX = 0;
        control.AnalogY = 0;
        control.AnalogValue = value;
        control.IsPressed = value > 0.0;
    }

    private static void ApplyStick(VisualControlState control, double normalizedX, double normalizedY)
    {
        var x = Math.Clamp(normalizedX, -1.0, 1.0);
        var y = Math.Clamp(normalizedY, -1.0, 1.0);
        var magnitude = Math.Clamp(StickMagnitude(x, y), 0.0, 1.0);
        control.AnalogX = x;
        control.AnalogY = y;
        control.AnalogValue = magnitude;
        control.IsPressed = magnitude > 0.0;
    }

    private static double StickMagnitude(double x, double y) =>
        Math.Clamp(Math.Sqrt((x * x) + (y * y)), 0.0, 1.0);

    private void SetSelectedControl(VisualControlState? control)
    {
        if (ReferenceEquals(_selectedControl, control))
        {
            return;
        }

        if (_selectedControl is not null)
        {
            _selectedControl.IsSelected = false;
        }

        _selectedControl = control;
        if (_selectedControl is not null)
        {
            _selectedControl.IsSelected = true;
        }

        HasSelectedControl = _selectedControl is not null;
        OnPropertyChanged(nameof(SelectedControl));
        RefreshSelectedControlDetail();
    }

    private void RefreshSelectedControlDetail()
    {
        if (_selectedControl is null)
        {
            SelectedControlTitle = NoControlTitle;
            SelectedControlStateText = NoControlHint;
            SelectedControlAttributionText = string.Empty;
            return;
        }

        SelectedControlTitle = $"{_selectedControl.Label} ({_selectedControl.SemanticId})";
        var frame = _displayFrame;
        if (frame is null)
        {
            SelectedControlStateText = "No controller frame available.";
            SelectedControlAttributionText = string.Empty;
            return;
        }

        SelectedControlStateText = DescribeControlVirtualValue(_selectedControl.SemanticId, frame.Virtual);
        var attributions = frame.Attribution
            .Where(item => AttributionMatchesControl(item.VirtualControlId, _selectedControl.SemanticId))
            .ToList();
        SelectedControlAttributionText = attributions.Count == 0
            ? "(no active physical input attributed)"
            : string.Join(
                "; ",
                attributions.Select(item => $"{item.PhysicalInputLabel} [{item.Source}: {item.SourceId}]"));
    }

    private static string DescribeControlVirtualValue(string semanticId, ControllerVirtualState state)
    {
        switch (semanticId)
        {
            case "Pad.LeftTrigger":
                return $"{state.LeftTrigger}/255 ({state.NormalizedLeftTrigger.ToString("0.000", CultureInfo.InvariantCulture)})";
            case "Pad.RightTrigger":
                return $"{state.RightTrigger}/255 ({state.NormalizedRightTrigger.ToString("0.000", CultureInfo.InvariantCulture)})";
            case "Pad.LeftStick":
                return FormatStick(state.LeftStickX, state.LeftStickY, state.NormalizedLeftStickX, state.NormalizedLeftStickY);
            case "Pad.RightStick":
                return FormatStick(state.RightStickX, state.RightStickY, state.NormalizedRightStickX, state.NormalizedRightStickY);
            default:
                return IsSemanticPressed(semanticId, state) ? "Pressed" : "Released";
        }
    }

    private static string FormatStick(short x, short y, double normalizedX, double normalizedY) =>
        $"X={x.ToString(CultureInfo.InvariantCulture)} ({normalizedX.ToString("0.000", CultureInfo.InvariantCulture)}), "
        + $"Y={y.ToString(CultureInfo.InvariantCulture)} ({normalizedY.ToString("0.000", CultureInfo.InvariantCulture)})";

    private static bool IsSemanticPressed(string semanticId, ControllerVirtualState state) => semanticId switch
    {
        "Pad.FaceSouth" => state.IsButtonPressed(XboxButton.A),
        "Pad.FaceEast" => state.IsButtonPressed(XboxButton.B),
        "Pad.FaceWest" => state.IsButtonPressed(XboxButton.X),
        "Pad.FaceNorth" => state.IsButtonPressed(XboxButton.Y),
        "Pad.LeftShoulder" => state.IsButtonPressed(XboxButton.LeftBumper),
        "Pad.RightShoulder" => state.IsButtonPressed(XboxButton.RightBumper),
        "Pad.MenuBack" => state.IsButtonPressed(XboxButton.Back),
        "Pad.MenuStart" => state.IsButtonPressed(XboxButton.Start),
        "Pad.SystemGuide" => state.IsButtonPressed(XboxButton.Guide),
        "Pad.LeftStickClick" => state.IsButtonPressed(XboxButton.LeftThumb),
        "Pad.RightStickClick" => state.IsButtonPressed(XboxButton.RightThumb),
        "Pad.DPadUp" => state.IsDpadPressed(XboxDpadDirection.Up),
        "Pad.DPadDown" => state.IsDpadPressed(XboxDpadDirection.Down),
        "Pad.DPadLeft" => state.IsDpadPressed(XboxDpadDirection.Left),
        "Pad.DPadRight" => state.IsDpadPressed(XboxDpadDirection.Right),
        "Pad.LeftTrigger" => state.LeftTrigger > 0,
        "Pad.RightTrigger" => state.RightTrigger > 0,
        "Pad.LeftStick" => state.LeftStickX != 0 || state.LeftStickY != 0,
        "Pad.RightStick" => state.RightStickX != 0 || state.RightStickY != 0,
        _ => false,
    };

    private static bool AttributionMatchesControl(string virtualControlId, string semanticId)
    {
        if (string.Equals(virtualControlId, semanticId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return semanticId switch
        {
            "Pad.LeftStick" => virtualControlId is "Pad.LeftStickX" or "Pad.LeftStickY",
            "Pad.RightStick" => virtualControlId is "Pad.RightStickX" or "Pad.RightStickY",
            _ => false,
        };
    }
}
