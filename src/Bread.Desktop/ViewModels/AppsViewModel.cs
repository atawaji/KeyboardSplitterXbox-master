namespace Bread.Desktop.ViewModels;

using System.Collections.ObjectModel;
using Bread.Core.Common;
using Bread.Desktop.Commands;
using Bread.Desktop.Services;

/// <summary>One first-party app row on the Apps page.</summary>
public sealed class BreadAppItemViewModel : ObservableObject
{
    private readonly AppsViewModel _owner;
    private readonly BreadAppDefinition _definition;
    private bool _isBusy;
    private string _statusText = string.Empty;
    private string _executablePathText = string.Empty;
    private bool _hasExecutable;

    public BreadAppItemViewModel(AppsViewModel owner, BreadAppDefinition definition)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
        LaunchCommand = new RelayCommand(Launch, () => !IsBusy);
        OpenFolderCommand = new RelayCommand(OpenFolder, () => !IsBusy);
        BuildCommand = new RelayCommand(Build, () => !IsBusy);
        Refresh();
    }

    public BreadAppDefinition Definition => _definition;

    public string Name => _definition.Name;

    public string Summary => _definition.Summary;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string ExecutablePathText
    {
        get => _executablePathText;
        private set => SetProperty(ref _executablePathText, value);
    }

    public bool HasExecutable
    {
        get => _hasExecutable;
        private set => SetProperty(ref _hasExecutable, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(LaunchText));
                LaunchCommand.RaiseCanExecuteChanged();
                OpenFolderCommand.RaiseCanExecuteChanged();
                BuildCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string LaunchText => IsBusy ? "Working..." : "Launch";

    public RelayCommand LaunchCommand { get; }

    public RelayCommand OpenFolderCommand { get; }

    public RelayCommand BuildCommand { get; }

    internal void Refresh()
    {
        var executable = _owner.Service.FindExecutable(_definition);
        HasExecutable = executable is not null;
        StatusText = executable is null ? "Not built" : "Ready to launch";
        ExecutablePathText = executable ?? _owner.Service.GetInstalledExecutablePath(_definition);
    }

    internal void CompleteBuild(BreadAppBuildResult result)
    {
        IsBusy = false;
        _owner.Report(result.Message, isError: !result.Success);
        Refresh();
    }

    private void Launch()
    {
        if (IsBusy)
        {
            return;
        }

        var result = _owner.Service.Launch(_definition);
        _owner.Report(result.Message, isError: !result.Success);
        Refresh();
    }

    private void OpenFolder()
    {
        if (IsBusy)
        {
            return;
        }

        var result = _owner.Service.OpenFolder(_definition);
        _owner.Report(result.Message, isError: !result.Success);
        Refresh();
    }

    private void Build()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        _owner.StartBuild(this);
    }
}

/// <summary>
/// View model for the Apps page. Lists first-party Bread apps, reports whether each is
/// available and launches, opens or builds them without coupling Bread to their projects.
/// </summary>
public sealed class AppsViewModel : ObservableObject, IDisposable
{
    private readonly StatusReporter _setStatus;
    private readonly Action<Action> _dispatch;
    private bool _disposed;

    public AppsViewModel(
        StatusReporter setStatus,
        Action<Action> dispatch,
        BreadAppsService? service = null)
    {
        _setStatus = setStatus ?? throw new ArgumentNullException(nameof(setStatus));
        _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
        Service = service ?? new BreadAppsService();
        foreach (var definition in BreadAppsCatalog.All)
        {
            Apps.Add(new BreadAppItemViewModel(this, definition));
        }

        LaunchFirstCommand = new RelayCommand(
            () => Apps.FirstOrDefault()?.LaunchCommand.Execute(null),
            () => Apps.Count > 0 && !Apps[0].IsBusy);
    }

    internal BreadAppsService Service { get; }

    public ObservableCollection<BreadAppItemViewModel> Apps { get; } = new();

    public RelayCommand LaunchFirstCommand { get; }

    public bool HasApps => Apps.Count > 0;

    /// <summary>Re-checks whether each app executable is present.</summary>
    public void Refresh()
    {
        if (_disposed)
        {
            return;
        }

        foreach (var app in Apps)
        {
            app.Refresh();
        }

        LaunchFirstCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(HasApps));
    }

    internal void Report(string message, bool isError) => _setStatus(message, isError);

    internal void StartBuild(BreadAppItemViewModel item)
    {
        LaunchFirstCommand.RaiseCanExecuteChanged();
        _ = Task.Run(async () =>
        {
            BreadAppBuildResult result;
            try
            {
                result = await Service.BuildAsync(item.Definition).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                result = new BreadAppBuildResult(false, $"Building {item.Definition.Name} failed: {exception.Message}");
            }

            _dispatch(() =>
            {
                if (_disposed)
                {
                    return;
                }

                item.CompleteBuild(result);
                LaunchFirstCommand.RaiseCanExecuteChanged();
            });
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        GC.SuppressFinalize(this);
    }
}
