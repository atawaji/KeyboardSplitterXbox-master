namespace Bread.Desktop.Tests;

using Avalonia.Media;
using Bread.Core.Domain;
using Bread.Core.Input;
using Bread.Desktop.Visualization;

public class VisualizationTests
{
    [Fact]
    public void ObjLoader_ParsesQuadsAndFixesInvertedWinding()
    {
        // A unit cube whose faces are wound inward (so the raw signed volume is negative).
        const string obj = """
            v -1 -1 -1
            v  1 -1 -1
            v  1  1 -1
            v -1  1 -1
            v -1 -1  1
            v  1 -1  1
            v  1  1  1
            v -1  1  1
            f 1 2 3 4
            f 5 8 7 6
            f 1 5 6 2
            f 2 6 7 3
            f 3 7 8 4
            f 4 8 5 1
            """;

        var mesh = ObjLoader.Parse(new StringReader(obj));

        Assert.Equal(8, mesh.Positions.Length);
        Assert.Equal(12, mesh.TriangleCount);
        Assert.Equal(8, mesh.Normals.Length);
        Assert.Equal(-1.0, mesh.Bounds.X, 6);
        Assert.Equal(2.0, mesh.Bounds.SizeX, 6);
        Assert.Equal(2.0, mesh.Bounds.SizeY, 6);
        Assert.Equal(2.0, mesh.Bounds.SizeZ, 6);

        for (var i = 0; i < mesh.Positions.Length; i++)
        {
            var outward = Vector3D.DotProduct(mesh.Normals[i], (Vector3D)mesh.Positions[i]);
            Assert.True(outward > 0.0, $"Vertex {i} normal {mesh.Normals[i]} points inward.");
        }
    }

    [Fact]
    public void ObjLoader_KeepsOutwardWindingAndSupportsNegativeIndices()
    {
        const string obj = """
            v 0 0 0
            v 1 0 0
            v 1 1 0
            v 0 1 0
            f 1 2 3
            f -4 -2 -1
            """;

        var mesh = ObjLoader.Parse(new StringReader(obj));

        Assert.Equal(4, mesh.Positions.Length);
        Assert.Equal(2, mesh.TriangleCount);
        Assert.All(mesh.Normals, normal =>
        {
            Assert.Equal(0.0, normal.X, 6);
            Assert.Equal(0.0, normal.Y, 6);
            Assert.Equal(1.0, normal.Z, 6);
        });
    }

    [Fact]
    public void ObjLoader_SkipsDegenerateAndInvalidFaces()
    {
        const string obj = """
            v 0 0 0
            v 1 0 0
            v 0 1 0
            f 1 2 3
            f 1 1 2
            f 1 2 9
            f 1 2
            f 1 2 0
            f 1 2 3 3
            """;

        var mesh = ObjLoader.Parse(new StringReader(obj));

        Assert.Equal(2, mesh.TriangleCount);
        Assert.All(mesh.Normals, normal => Assert.True(normal.Z > 0.0));
    }

    [Fact]
    public void ObjLoader_EmptyOrInvalidInput_ReturnsEmptyMesh()
    {
        var empty = ObjLoader.Parse(new StringReader("# nothing here\nvn 0 0 1\nvt 0 0\n"));
        Assert.Empty(empty.Positions);
        Assert.Empty(empty.Normals);
        Assert.Empty(empty.TriangleIndices);
        Assert.Equal(0, empty.TriangleCount);
        Assert.True(empty.Bounds.IsEmpty);

        var degenerate = ObjLoader.Parse(new StringReader("v 0 0 0\nv 1 0 0\nv 2 0 0\nf 1 2 3\n"));
        Assert.Equal(0, degenerate.TriangleCount);
        Assert.True(degenerate.Bounds.IsEmpty);
    }

    [Fact]
    public void ModelInfo_ParsesManifestFieldsAndDefaults()
    {
        const string json = "\uFEFF" + """
            {
              // global colour is used when a part does not specify one
              "global_material": { "color": [0.5, 0.5, 0.5] },
              "parts": [
                {
                  "filename": "base.obj",
                  "name": "Base",
                  "input_binding": "gamepad:",
                  "parent": -1,
                  "color": [1.0, 0.0, 0.5],
                  "position": [1.0, 2.0, -3.0],
                  "rotation": [10.0, 20.0, 30.0],
                  "travel": [0.0, -0.01, 0.0],
                  "pivot_offset": [0.0, 0.1, 0.0],
                  "trigger_max": 0.436332,
                  "stick_max": 0.5,
                  "specular": 0.25,
                  "shininess": 48.0,
                  "visible": true,
                  "isTrigger": true,
                  "isTouchpad": false
                },
                {
                  "filename": "button.obj",
                  "name": "Button",
                  "input_binding": "gamepad:b0",
                  "parent": 0,
                  "visible": false
                }
              ]
            }
            """;

        var info = ModelInfo.Parse(json);

        Assert.Equal(Color.FromRgb(128, 128, 128), info.GlobalColor);
        Assert.Equal(2, info.Parts.Count);

        var basePart = info.Parts[0];
        Assert.Equal(0, basePart.Index);
        Assert.Equal("base.obj", basePart.FileName);
        Assert.Equal("Base", basePart.Name);
        Assert.Equal("gamepad:", basePart.InputBinding);
        Assert.Equal(-1, basePart.ParentIndex);
        Assert.Equal(Color.FromRgb(255, 0, 128), basePart.Color);
        Assert.Equal(new Vector3D(1, 2, -3), basePart.Position);
        Assert.Equal(new Vector3D(10, 20, 30), basePart.Rotation);
        Assert.Equal(new Vector3D(0, -0.01, 0), basePart.Travel);
        Assert.Equal(new Vector3D(0, 0.1, 0), basePart.PivotOffset);
        Assert.Equal(0.436332, basePart.TriggerMax, 6);
        Assert.Equal(0.5, basePart.StickMax, 6);
        Assert.Equal(0.25, basePart.Specular, 6);
        Assert.Equal(48.0, basePart.Shininess, 6);
        Assert.True(basePart.Visible);
        Assert.True(basePart.IsTrigger);
        Assert.False(basePart.IsTouchpad);

        var button = info.Parts[1];
        Assert.Equal(1, button.Index);
        Assert.Equal(0, button.ParentIndex);
        Assert.Equal(info.GlobalColor, button.Color);
        Assert.False(button.Visible);
        Assert.Equal(default, button.Position);
        Assert.Equal(default, button.Travel);
        Assert.False(button.IsTrigger);
        Assert.True(button.Shininess > 0.0);
    }

    [Theory]
    [InlineData("keyboard:key_a", InputKey.A)]
    [InlineData("keyboard:key_Z", InputKey.Z)]
    [InlineData("keyboard:key_0", InputKey.Zero)]
    [InlineData("keyboard:key_6", InputKey.Six)]
    [InlineData("keyboard:key_-", InputKey.DashUnderscore)]
    [InlineData("keyboard:key_=", InputKey.PlusEquals)]
    [InlineData("keyboard:key_[", InputKey.OpenBracketBrace)]
    [InlineData("keyboard:key_]", InputKey.CloseBracketBrace)]
    [InlineData("keyboard:key_\\", InputKey.BackslashPipe)]
    [InlineData("keyboard:key_;", InputKey.SemicolonColon)]
    [InlineData("keyboard:key_'", InputKey.SingleDoubleQuote)]
    [InlineData("keyboard:key_,", InputKey.CommaLeftArrow)]
    [InlineData("keyboard:key_.", InputKey.PeriodRightArrow)]
    [InlineData("keyboard:key_/", InputKey.ForwardSlashQuestionMark)]
    [InlineData("keyboard:key_`", InputKey.Tilde)]
    [InlineData("keyboard:key_left shift", InputKey.LeftShift)]
    [InlineData("keyboard:key_right shift", InputKey.RightShift)]
    [InlineData("keyboard:key_left ctrl", InputKey.LeftControl)]
    [InlineData("keyboard:key_right ctrl", InputKey.RightControl)]
    [InlineData("keyboard:key_left alt", InputKey.LeftAlt)]
    [InlineData("keyboard:key_right alt", InputKey.RightAlt)]
    [InlineData("keyboard:key_left gui", InputKey.LeftWindows)]
    [InlineData("keyboard:key_return", InputKey.Enter)]
    [InlineData("keyboard:key_escape", InputKey.Escape)]
    [InlineData("keyboard:key_backspace", InputKey.Backspace)]
    [InlineData("keyboard:key_tab", InputKey.Tab)]
    [InlineData("keyboard:key_space", InputKey.Space)]
    [InlineData("keyboard:key_capslock", InputKey.CapsLock)]
    [InlineData("keyboard:key_pause", InputKey.Break)]
    [InlineData("keyboard:key_printscreen", InputKey.PrintScreen)]
    [InlineData("keyboard:key_delete", InputKey.Delete)]
    [InlineData("keyboard:key_home", InputKey.Home)]
    [InlineData("keyboard:key_end", InputKey.End)]
    [InlineData("keyboard:key_pageup", InputKey.PageUp)]
    [InlineData("keyboard:key_pagedown", InputKey.PageDown)]
    [InlineData("keyboard:key_up", InputKey.Up)]
    [InlineData("keyboard:key_down", InputKey.Down)]
    [InlineData("keyboard:key_left", InputKey.Left)]
    [InlineData("keyboard:key_right", InputKey.Right)]
    [InlineData("keyboard:key_f1", InputKey.F1)]
    [InlineData("keyboard:key_f12", InputKey.F12)]
    public void ModelBindingMapper_ParsesKeyboardBindings(string binding, InputKey expected)
    {
        Assert.True(ModelBindingMapper.TryParseKeyboardKey(binding, out var key));
        Assert.Equal(expected, key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("keyboard:")]
    [InlineData("keyboard:key_")]
    [InlineData("keyboard:key_fn")]
    [InlineData("keyboard:key_f13")]
    [InlineData("keyboard:key_unknown")]
    [InlineData("gamepad:b0")]
    public void ModelBindingMapper_RejectsUnknownKeyboardBindings(string? binding)
    {
        Assert.False(ModelBindingMapper.TryParseKeyboardKey(binding, out var key));
        Assert.Equal(InputKey.None, key);
    }

    [Theory]
    [InlineData("gamepad:b0", "Pad.FaceSouth")]
    [InlineData("gamepad:b1", "Pad.FaceEast")]
    [InlineData("gamepad:b2", "Pad.FaceWest")]
    [InlineData("gamepad:b3", "Pad.FaceNorth")]
    [InlineData("gamepad:b4", "Pad.MenuBack")]
    [InlineData("gamepad:b5", "Pad.SystemGuide")]
    [InlineData("gamepad:b6", "Pad.MenuStart")]
    [InlineData("gamepad:b7", "Pad.LeftStickClick")]
    [InlineData("gamepad:b8", "Pad.RightStickClick")]
    [InlineData("gamepad:b9", "Pad.LeftShoulder")]
    [InlineData("gamepad:b10", "Pad.RightShoulder")]
    [InlineData("gamepad:b11", "Pad.DPadUp")]
    [InlineData("gamepad:b12", "Pad.DPadDown")]
    [InlineData("gamepad:b13", "Pad.DPadLeft")]
    [InlineData("gamepad:b14", "Pad.DPadRight")]
    [InlineData("gamepad:b20", "Pad.Touchpad")]
    [InlineData("gamepad:leftstick", "Pad.LeftStick")]
    [InlineData("gamepad:rightstick", "Pad.RightStick")]
    [InlineData("gamepad:a4", "Pad.LeftTrigger")]
    [InlineData("gamepad:a5", "Pad.RightTrigger")]
    public void ModelBindingMapper_MapsControllerBindings(string binding, string expectedSemanticId)
    {
        Assert.Equal(expectedSemanticId, ModelBindingMapper.GetControllerSemanticId(binding));
    }

    [Fact]
    public void ModelBindingMapper_ResolvesControllerControlIdsPerLayout()
    {
        var xbox = XboxControllerLayout.Create();
        var dualSense = DualSenseControllerLayout.Create();

        Assert.Equal("face_a", ModelBindingMapper.GetControllerControlId("gamepad:b0", xbox));
        Assert.Equal("face_cross", ModelBindingMapper.GetControllerControlId("gamepad:b0", dualSense));
        Assert.Equal("left_stick_click", ModelBindingMapper.GetControllerControlId("gamepad:b7", xbox));
        Assert.Equal("left_stick_click", ModelBindingMapper.GetControllerControlId("gamepad:b7", dualSense));
        Assert.Equal("touchpad", ModelBindingMapper.GetControllerControlId("gamepad:b20", dualSense));
        Assert.Null(ModelBindingMapper.GetControllerControlId("gamepad:b20", xbox));
        Assert.Null(ModelBindingMapper.GetControllerControlId("gamepad:unknown", xbox));
        Assert.Null(ModelBindingMapper.GetControllerControlId("keyboard:key_a", xbox));
        Assert.Null(ModelBindingMapper.GetControllerControlId(null, xbox));
    }

    [Fact]
    public void KeyboardModel_CoversEveryBindingAndKeepsLegendsSeparate()
    {
        var model = VisualModel.Load(ModelPaths.GetModelDirectory(ModelPaths.Keyboard));

        Assert.True(model.Parts.Count > 100);
        Assert.False(model.Bounds.IsEmpty);
        Assert.True(model.Radius > 1.0);

        var parsedKeys = new Dictionary<InputKey, VisualModelPart>();
        foreach (var part in model.Parts)
        {
            if (ModelBindingMapper.TryParseKeyboardKey(part.Info.InputBinding, out var key))
            {
                Assert.False(parsedKeys.ContainsKey(key), $"Duplicate key binding for {key}.");
                parsedKeys[key] = part;
            }
        }

        Assert.Equal(83, parsedKeys.Count);
        foreach (var key in new[]
        {
            InputKey.A, InputKey.Z, InputKey.Zero, InputKey.Nine, InputKey.Escape, InputKey.Enter,
            InputKey.Space, InputKey.LeftShift, InputKey.RightControl, InputKey.LeftAlt,
            InputKey.LeftWindows, InputKey.Break, InputKey.PrintScreen, InputKey.Delete,
            InputKey.Up, InputKey.Down, InputKey.Left, InputKey.Right,
            InputKey.F1, InputKey.F12, InputKey.Tilde, InputKey.BackslashPipe,
        })
        {
            Assert.True(parsedKeys.ContainsKey(key), $"Missing 3D key binding for {key}.");
        }

        var legends = model.Parts.Where(part => part.IsLegend).ToList();
        Assert.NotEmpty(legends);
        Assert.All(legends, legend => Assert.NotNull(legend.Parent));

        // A legend follows its parent key's transform but is skipped when styling the parent.
        var aButton = parsedKeys[InputKey.A];
        var legend = model.Parts.First(part => part.IsLegend && ReferenceEquals(part.Parent, aButton));
        aButton.Tag = InputKey.A;
        aButton.SetState(PartVisualState.Selected);
        Assert.Equal(PartVisualState.Selected, aButton.VisualState);
        Assert.Equal(PartVisualState.Normal, legend.VisualState);

        var legendMaterial = legend.Geometry.Material;
        aButton.SetState(PartVisualState.Pressed);
        Assert.Same(legendMaterial, legend.Geometry.Material);
        Assert.Equal(PartVisualState.Normal, legend.VisualState);
    }

    [Theory]
    [InlineData(ModelPaths.XboxOne, "face_a")]
    [InlineData(ModelPaths.DualSense, "face_cross")]
    public void ControllerModel_CoversEveryLayoutControlAndPressesIndependently(string modelName, string faceControlId)
    {
        var layout = modelName == ModelPaths.DualSense
            ? DualSenseControllerLayout.Create()
            : XboxControllerLayout.Create();
        var model = VisualModel.Load(ModelPaths.GetModelDirectory(modelName));

        Assert.NotEmpty(model.Parts);
        Assert.False(model.Bounds.IsEmpty);
        Assert.True(model.Radius > 1.0);

        var mappedControls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var taggedParts = new List<VisualModelPart>();
        foreach (var part in model.Parts)
        {
            var controlId = ModelBindingMapper.GetControllerControlId(part.Info.InputBinding, layout);
            if (controlId is null)
            {
                continue;
            }

            part.Tag = controlId;
            mappedControls.Add(controlId);
            taggedParts.Add(part);
        }

        // Every control in the layout is reachable on the 3D model, and no model binding is orphaned.
        Assert.All(layout.Controls, control => Assert.Contains(control.ControlId, mappedControls));
        Assert.Equal(
            layout.Controls.Select(control => control.ControlId).OrderBy(id => id, StringComparer.Ordinal),
            mappedControls.OrderBy(id => id, StringComparer.Ordinal));

        var face = taggedParts.Single(part => string.Equals(part.Tag as string, faceControlId, StringComparison.OrdinalIgnoreCase));
        var materialBefore = face.Geometry.Material;
        face.SetState(PartVisualState.Selected);
        var selectedMaterial = face.Geometry.Material;
        Assert.NotSame(materialBefore, selectedMaterial);
        Assert.Equal(PartVisualState.Selected, face.VisualState);

        face.SetState(PartVisualState.Selected);
        Assert.Same(selectedMaterial, face.Geometry.Material);

        // Pressing moves the mesh through its travel transform.
        var idleTransform = face.Geometry.Transform!.Value;
        face.SetPress(1.0);
        var pressedTransform = face.Geometry.Transform!.Value;
        Assert.NotEqual(idleTransform, pressedTransform);

        face.SetPress(2.5);
        Assert.Equal(pressedTransform, face.Geometry.Transform!.Value);

        face.SetPress(0.0);
        Assert.Equal(idleTransform, face.Geometry.Transform!.Value);
    }

    [Fact]
    public void ControllerModel_PropagatesStateToUntaggedChildrenOnly()
    {
        var layout = XboxControllerLayout.Create();
        var model = VisualModel.Load(ModelPaths.GetModelDirectory(ModelPaths.XboxOne));
        foreach (var part in model.Parts)
        {
            var controlId = ModelBindingMapper.GetControllerControlId(part.Info.InputBinding, layout);
            if (controlId is not null)
            {
                part.Tag = controlId;
            }
        }

        var ring = model.Parts.Single(part => part.Info.FileName == "left_ring.obj");
        Assert.Equal("left_stick", ring.Tag);
        var shaft = model.Parts.Single(part => part.Info.FileName == "left_stick.obj");
        var cap = model.Parts.Single(part => part.Info.FileName == "left_cap.obj");
        Assert.Same(ring, shaft.Parent);
        Assert.Same(ring, cap.Parent);
        Assert.Null(shaft.Tag);
        Assert.Equal("left_stick_click", cap.Tag);

        ring.SetState(PartVisualState.Mapped);

        Assert.Equal(PartVisualState.Mapped, ring.VisualState);
        Assert.Equal(PartVisualState.Mapped, shaft.VisualState);
        Assert.Equal(PartVisualState.Normal, cap.VisualState);

        // The shaft resolves clicks/hover to the stick ring while the clickable cap resolves to itself.
        Assert.Same(ring, shaft.ResolveTarget());
        Assert.Same(cap, cap.ResolveTarget());
    }

    [Fact]
    public void ControllerModel_TriggersRotateWhenPressed()
    {
        var model = VisualModel.Load(ModelPaths.GetModelDirectory(ModelPaths.XboxOne));
        var trigger = model.Parts.Single(part => part.Info.FileName == "left_trigger.obj");

        Assert.True(trigger.Info.TriggerMax > 0.0);
        var idle = trigger.Geometry.Transform!.Value;
        trigger.SetPress(0.5);
        Assert.NotEqual(idle, trigger.Geometry.Transform!.Value);
        trigger.SetPress(0.0);
        Assert.Equal(idle, trigger.Geometry.Transform!.Value);
    }

    [Fact]
    public void ControllerModel_SticksTiltWithDirectionAndChildrenFollow()
    {
        var model = VisualModel.Load(ModelPaths.GetModelDirectory(ModelPaths.XboxOne));
        var ring = model.Parts.Single(part => part.Info.FileName == "left_ring.obj");
        var shaft = model.Parts.Single(part => part.Info.FileName == "left_stick.obj");
        var cap = model.Parts.Single(part => part.Info.FileName == "left_cap.obj");
        Assert.Same(ring, shaft.Parent);
        Assert.Same(ring, cap.Parent);

        var idleRing = ring.Geometry.Transform!.Value;
        var idleShaft = shaft.Geometry.Transform!.Value;
        var idleCap = cap.Geometry.Transform!.Value;
        var probe = new Point3D(0, 1, 0);
        var idlePoint = idleRing.Value.Transform(probe);

        ring.SetStick(1, 0);
        var rightTransform = ring.Geometry.Transform!.Value;
        var rightPoint = rightTransform.Value.Transform(probe);
        Assert.True(rightPoint.X > idlePoint.X + 0.05, "Positive X should tilt the stick toward +X.");
        Assert.Equal(idlePoint.Z, rightPoint.Z, 6);
        Assert.NotEqual(idleShaft, shaft.Geometry.Transform!.Value);
        Assert.NotEqual(idleCap, cap.Geometry.Transform!.Value);

        ring.SetStick(0, 1);
        var upPoint = ring.Geometry.Transform!.Value.Value.Transform(probe);
        Assert.True(upPoint.Z < idlePoint.Z - 0.05, "Positive Y should tilt the stick toward -Z.");
        Assert.Equal(idlePoint.X, upPoint.X, 6);

        // Out-of-range vectors are clamped and zero restores the idle transform.
        ring.SetStick(4, -4);
        ring.SetStick(0, 0);
        Assert.Equal(idleRing, ring.Geometry.Transform!.Value);
        Assert.Equal(idleShaft, shaft.Geometry.Transform!.Value);
        Assert.Equal(idleCap, cap.Geometry.Transform!.Value);
    }

    [Fact]
    public void ModelPaths_ResolveBundledModelFolders()
    {
        foreach (var name in new[] { ModelPaths.Keyboard, ModelPaths.Mouse, ModelPaths.XboxOne, ModelPaths.DualSense })
        {
            var directory = ModelPaths.GetModelDirectory(name);
            Assert.True(File.Exists(Path.Combine(directory, "info.json")), $"Missing info.json in {directory}.");
            Assert.NotEmpty(Directory.GetFiles(directory, "*.obj"));
        }
    }
}
