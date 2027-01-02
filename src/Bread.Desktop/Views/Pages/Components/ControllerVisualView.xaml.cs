namespace Bread.Desktop.Views.Pages.Components;

using System.Collections.Specialized;
using System.ComponentModel;
using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Bread.Core.Input;
using Bread.Desktop.ViewModels;
using Bread.Desktop.Visualization;

/// <summary>
/// Visual controller view: renders the real 3D Xbox / DualSense model with orbit/zoom/pan and
/// maps part highlights and clicks onto any <see cref="IControllerVisualSource"/> (the visual
/// mapper or the controller testing studio).
/// </summary>
public partial class ControllerVisualView : UserControl
{
    private const double DefaultYaw = 0.0;
    private const double DefaultPitch = 56.0;

    private readonly Dictionary<string, List<VisualModelPart>> _partsByControlId = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<VisualControlState> _subscribedStates = new();

    private IControllerVisualSource? _vm;
    private VisualModel? _model;
    private string? _loadedLayoutId;
    private string? _loadedModelName;
    private bool _modelLoadFailed;
    private VisualControlState? _hoveredState;

    public ControllerVisualView()
    {
        InitializeComponent();
        ModelView.PartClicked += OnPartClicked;
        ModelView.HoverChanged += OnHoverChanged;
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as IControllerVisualSource);
    }

    private void OnUnloaded(object? sender, RoutedEventArgs e)
    {
        DetachViewModel();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (IsLoaded)
        {
            AttachViewModel(DataContext as IControllerVisualSource);
        }
    }

    private void AttachViewModel(IControllerVisualSource? vm)
    {
        if (ReferenceEquals(_vm, vm))
        {
            if (vm is not null)
            {
                SyncModelWithLayout();
                SyncAllStates();
            }

            return;
        }

        DetachViewModel();
        _vm = vm;
        if (_vm is null)
        {
            return;
        }

        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.ControlStates.CollectionChanged += OnControlStatesChanged;
        SyncModelWithLayout();
        SyncAllStates();
    }

    private void DetachViewModel()
    {
        if (_vm is null)
        {
            return;
        }

        _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm.ControlStates.CollectionChanged -= OnControlStatesChanged;
        ClearHover();
        UnsubscribeAllStates();
        _vm = null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IControllerVisualSource.SelectedControllerLayout))
        {
            SyncModelWithLayout();
            SyncAllStates();
        }
        else if (e.PropertyName is nameof(VisualMapperViewModel.SelectedControl)
            or nameof(VisualMapperViewModel.SelectedKey))
        {
            SyncAllStates();
        }
    }

    private void OnControlStatesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        EnsureHoverIsCurrent();
        SyncAllStates();
    }

    private void EnsureHoverIsCurrent()
    {
        if (_hoveredState is not null && (_vm is null || !_vm.ControlStates.Contains(_hoveredState)))
        {
            ClearHover();
        }
    }

    private void ClearHover()
    {
        if (_hoveredState is not null)
        {
            _hoveredState.IsHovered = false;
            _hoveredState = null;
        }

        ModelView.SetHoverText(null);
    }

    private void UnsubscribeAllStates()
    {
        foreach (var state in _subscribedStates)
        {
            state.PropertyChanged -= OnControlStatePropertyChanged;
        }

        _subscribedStates.Clear();
    }

    private void SyncModelWithLayout()
    {
        var layout = _vm?.SelectedControllerLayout;
        if (layout is null)
        {
            return;
        }

        var modelName = string.Equals(layout.LayoutId, DualSenseControllerLayout.LayoutId, StringComparison.OrdinalIgnoreCase)
            ? ModelPaths.DualSense
            : ModelPaths.XboxOne;

        if (string.Equals(_loadedLayoutId, layout.LayoutId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_loadedModelName, modelName, StringComparison.OrdinalIgnoreCase) &&
            _model is not null && !_modelLoadFailed)
        {
            if (!ReferenceEquals(ModelView.Model, _model))
            {
                ModelView.SetModel(_model, DefaultYaw, DefaultPitch);
                ModelView.SetMessage(null);
            }

            return;
        }

        ClearHover();
        _loadedLayoutId = layout.LayoutId;
        _loadedModelName = modelName;
        _modelLoadFailed = false;

        try
        {
            var directory = ModelPaths.GetModelDirectory(modelName);
            _model = VisualModel.Load(directory);
        }
        catch (Exception exception)
        {
            _model = null;
            _modelLoadFailed = true;
            _partsByControlId.Clear();
            ModelView.SetModel(null, DefaultYaw, DefaultPitch);
            ModelView.SetMessage("3D controller model could not be loaded. " + exception.Message);
            return;
        }

        MapParts(layout);
        ModelView.SetModel(_model, DefaultYaw, DefaultPitch);
        ModelView.SetMessage(null);
    }

    private void MapParts(ControllerLayoutDefinition layout)
    {
        _partsByControlId.Clear();
        if (_model is null)
        {
            return;
        }

        foreach (var part in _model.Parts)
        {
            part.Tag = null;
            var controlId = ModelBindingMapper.GetControllerControlId(part.Info.InputBinding, layout);
            if (controlId is null)
            {
                continue;
            }

            part.Tag = controlId;
            if (!_partsByControlId.TryGetValue(controlId, out var list))
            {
                list = new List<VisualModelPart>();
                _partsByControlId[controlId] = list;
            }

            list.Add(part);
        }
    }

    private void SyncAllStates()
    {
        if (_vm is null)
        {
            return;
        }

        foreach (var oldState in _subscribedStates.Where(state => !_vm.ControlStates.Contains(state)).ToList())
        {
            oldState.PropertyChanged -= OnControlStatePropertyChanged;
            _subscribedStates.Remove(oldState);
        }

        foreach (var state in _vm.ControlStates)
        {
            if (_subscribedStates.Add(state))
            {
                state.PropertyChanged += OnControlStatePropertyChanged;
            }

            ApplyControlState(state);
        }
    }

    private void OnControlStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is VisualControlState state)
        {
            ApplyControlState(state);
        }
    }

    private void ApplyControlState(VisualControlState state)
    {
        if (!_partsByControlId.TryGetValue(state.ControlId, out var parts))
        {
            return;
        }

        var visualState = state.IsPressed ? PartVisualState.Pressed
            : state.IsSelected ? PartVisualState.Selected
            : state.IsHovered ? PartVisualState.Hover
            : state.IsMapped ? PartVisualState.Mapped
            : PartVisualState.Normal;

        // Analog controls (triggers, sticks) travel proportionally to their value; digital
        // buttons travel fully when pressed.
        var isAnalogControl = state.Definition.ControlType is ControllerControlType.Trigger
            or ControllerControlType.Stick;
        var press = Math.Clamp(
            isAnalogControl ? state.AnalogValue : state.IsPressed ? 1.0 : 0.0,
            0.0,
            1.0);

        var isStick = state.Definition.ControlType == ControllerControlType.Stick;
        foreach (var part in parts)
        {
            part.SetState(visualState);
            if (isStick)
            {
                part.SetStick(state.AnalogX, state.AnalogY);
            }
            else
            {
                part.SetPress(press);
            }
        }
    }

    private void OnHoverChanged(VisualModelPart? part)
    {
        VisualControlState? newState = null;
        string? hoverText = null;

        if (part?.Tag is string controlId && _vm is not null)
        {
            newState = _vm.ControlStates.FirstOrDefault(state =>
                string.Equals(state.ControlId, controlId, StringComparison.OrdinalIgnoreCase));
            hoverText = newState?.Label ?? controlId;
        }

        if (ReferenceEquals(newState, _hoveredState))
        {
            ModelView.SetHoverText(hoverText);
            return;
        }

        if (_hoveredState is not null)
        {
            _hoveredState.IsHovered = false;
        }

        _hoveredState = newState;
        if (_hoveredState is not null)
        {
            _hoveredState.IsHovered = true;
        }

        ModelView.SetHoverText(hoverText);
    }

    private void OnPartClicked(VisualModelPart? part)
    {
        if (_vm is null)
        {
            return;
        }

        if (part?.Tag is string controlId)
        {
            _vm.SelectControl(controlId);
        }
        else
        {
            _vm.ClearSelection();
        }
    }
}
