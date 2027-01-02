namespace Bread.Desktop.Tests;

using System.Text.Json;
using Bread.Core.Input;
using Bread.Desktop.ViewModels;
using Bread.Desktop.Visualization;

public class MouseVisualTests
{
    private static string MouseDirectory => ModelPaths.GetModelDirectory(ModelPaths.Mouse);

    [Fact]
    public void MouseModelAssets_AreBundledAndDeclareEveryPart()
    {
        var directory = MouseDirectory;
        Assert.True(File.Exists(Path.Combine(directory, "info.json")));
        Assert.NotEmpty(Directory.GetFiles(directory, "*.obj"));

        var info = ModelInfo.Load(Path.Combine(directory, "info.json"));
        Assert.NotEmpty(info.Parts);
        foreach (var part in info.Parts)
        {
            Assert.True(
                File.Exists(Path.Combine(directory, part.FileName)),
                $"Missing mouse mesh {part.FileName}.");
        }

        Assert.Contains(info.Parts, part => part.FileName == "mousepad.obj" && !part.Visible);
        Assert.Contains(info.Parts, part => part.FileName == "left_click.obj" && part.Visible && part.InputBinding == "mouse:mouse_left");
        Assert.Contains(info.Parts, part => part.FileName == "right_click.obj" && part.Visible && part.InputBinding == "mouse:mouse_right");
        Assert.Contains(info.Parts, part => part.FileName == "wheel_inner.obj" && part.Visible && part.InputBinding == "mouse:mouse_middle");
        Assert.Contains(info.Parts, part => part.FileName == "wheel_outer.obj" && part.Visible && part.InputBinding == "mouse:mouse_scroll_xy");
        Assert.Contains(info.Parts, part => part.FileName == "Touch_Point.obj" && part.Visible && part.InputBinding == "mouse:mouse_xy");
        Assert.Contains(info.Parts, part => part.FileName == "button_4.obj" && part.Visible && part.InputBinding == "mouse:mouse_4");
        Assert.Contains(info.Parts, part => part.FileName == "button_3.obj" && part.Visible && part.InputBinding == "mouse:mouse_5");
    }

    [Fact]
    public void MouseModel_HierarchyKeepsPartsVisibleAndOnlyWheelOuterNested()
    {
        var info = ModelInfo.Load(Path.Combine(MouseDirectory, "info.json"));
        var wheelInner = info.Parts.Single(part => part.FileName == "wheel_inner.obj");
        var wheelOuter = info.Parts.Single(part => part.FileName == "wheel_outer.obj");

        Assert.Equal(-1, wheelInner.ParentIndex);
        Assert.Equal(wheelInner.Index, wheelOuter.ParentIndex);
        foreach (var part in info.Parts.Where(part => part.FileName != "wheel_outer.obj"))
        {
            Assert.Equal(-1, part.ParentIndex);
        }

        var model = VisualModel.Load(MouseDirectory);
        var innerPart = model.Parts.Single(part => part.Info.FileName == "wheel_inner.obj");
        var outerPart = model.Parts.Single(part => part.Info.FileName == "wheel_outer.obj");
        Assert.Same(innerPart, outerPart.Parent);
        Assert.Null(innerPart.Parent);
        Assert.Null(model.Parts.Single(part => part.Info.FileName == "shell.obj").Parent);
        Assert.Null(model.Parts.Single(part => part.Info.FileName == "Touch_Point.obj").Parent);
        Assert.Null(model.Parts.Single(part => part.Info.FileName == "left_click.obj").Parent);

        // Scaling/translating an outer wheel part must not displace the shell or touch point.
        var shell = model.Parts.Single(part => part.Info.FileName == "shell.obj");
        var shellIdle = shell.Geometry.Transform!.Value;
        innerPart.SetPress(1.0);
        outerPart.SetPress(1.0);
        Assert.Equal(shellIdle, shell.Geometry.Transform!.Value);
    }

    [Fact]
    public void MouseModelMetadata_MatchesAboutCreditAndRecordsSource()
    {
        var info = ModelInfo.Load(Path.Combine(MouseDirectory, "info.json"));
        var about = new AboutViewModel(_ => { });
        var credit = about.ModelCredits.Single(entry => entry.Name == "Mouse model");

        Assert.Equal("CaptGalaxyStar", info.Author);
        Assert.Equal(credit.Credit, info.Author);
        Assert.Equal(credit.Url, info.Source);
        Assert.Contains("Credit-only", info.License, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CaptGalaxyStar", info.Description, StringComparison.Ordinal);
        Assert.Contains("Credit-only", credit.License, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(info.License, credit.License, StringComparison.Ordinal);
    }

    [Fact]
    public void VisualModel_LoadsMouseAndSkipsInvisibleParts()
    {
        var info = ModelInfo.Load(Path.Combine(MouseDirectory, "info.json"));
        var first = VisualModel.Load(MouseDirectory);
        var second = VisualModel.Load(MouseDirectory);

        Assert.NotEmpty(first.Parts);
        Assert.False(first.Bounds.IsEmpty);
        Assert.True(first.Radius > 0.0);
        Assert.Equal(info.Parts.Count(part => part.Visible), first.Parts.Count);
        Assert.DoesNotContain(first.Parts, part => part.Info.FileName == "mousepad.obj");

        // Every visible manifest part loads with its own scene wrapper and geometry.
        foreach (var expected in info.Parts.Where(part => part.Visible))
        {
            var part = first.Parts.Single(candidate => candidate.Info.FileName == expected.FileName);
            Assert.Equal(expected.InputBinding, part.Info.InputBinding);
            Assert.True(part.IsVisible);
            Assert.NotNull(part.Geometry.Material);
        }

        // Loading again yields fresh wrappers over the cached mesh data.
        var firstLeft = first.Parts.Single(part => part.Info.FileName == "left_click.obj");
        var secondLeft = second.Parts.Single(part => part.Info.FileName == "left_click.obj");
        Assert.NotSame(firstLeft, secondLeft);
        Assert.NotSame(firstLeft.Geometry, secondLeft.Geometry);
    }

    [Fact]
    public void MouseModel_SetVisibleHidesAndRestoresGeometryMaterial()
    {
        var model = VisualModel.Load(MouseDirectory);
        var left = model.Parts.Single(part => part.Info.FileName == "left_click.obj");
        var originalFront = left.Geometry.Material;
        var originalBack = left.Geometry.BackMaterial;
        Assert.NotNull(originalFront);
        Assert.NotNull(originalBack);

        left.SetVisible(false);

        Assert.False(left.IsVisible);
        Assert.Null(left.Geometry.Material);
        Assert.Null(left.Geometry.BackMaterial);

        left.SetVisible(true);

        Assert.True(left.IsVisible);
        Assert.Same(originalFront, left.Geometry.Material);
        Assert.Same(originalBack, left.Geometry.BackMaterial);

        // Highlight state survives a hide/show cycle.
        left.SetState(PartVisualState.Selected);
        var selected = left.Geometry.Material;
        left.SetVisible(false);
        left.SetVisible(true);
        Assert.Same(selected, left.Geometry.Material);
    }

    [Theory]
    [InlineData("mouse:mouse_left", MouseControls.Left)]
    [InlineData("mouse:mouse_right", MouseControls.Right)]
    [InlineData("mouse:mouse_middle", MouseControls.Middle)]
    [InlineData("mouse:mouse_4", MouseControls.Button4)]
    [InlineData("mouse:mouse_5", MouseControls.Button5)]
    [InlineData("mouse:mouse_scroll_xy", MouseControls.WheelUp)]
    [InlineData("mouse:mouse_hscroll", MouseControls.WheelLeft)]
    [InlineData("mouse:mouse_xy", MouseControls.Movement)]
    public void MouseBindingMapper_ResolvesControlId(string binding, string expected)
    {
        Assert.Equal(expected, ModelBindingMapper.GetMouseControlId(binding));
        Assert.Contains(expected, ModelBindingMapper.GetMouseControlIds(binding));
    }

    [Fact]
    public void MouseBindingMapper_CoversAllBoundModelPartsAndScrollPair()
    {
        var model = VisualModel.Load(MouseDirectory);
        var boundControls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in model.Parts)
        {
            var ids = ModelBindingMapper.GetMouseControlIds(part.Info.InputBinding);
            foreach (var id in ids)
            {
                Assert.Contains(ids, id => MouseControls.IsKnownControlId(id));
                part.Tag = ModelBindingMapper.GetMouseControlId(part.Info.InputBinding);
                boundControls.Add(id);
            }
        }

        Assert.Contains(MouseControls.Left, boundControls);
        Assert.Contains(MouseControls.Right, boundControls);
        Assert.Contains(MouseControls.Middle, boundControls);
        Assert.Contains(MouseControls.Button4, boundControls);
        Assert.Contains(MouseControls.Button5, boundControls);
        Assert.Contains(MouseControls.WheelUp, boundControls);
        Assert.Contains(MouseControls.WheelDown, boundControls);
        Assert.Contains(MouseControls.Movement, boundControls);

        // Shell, DPI buttons and the hidden mousepad carry no interactive binding.
        foreach (var shell in model.Parts.Where(part => part.Info.FileName is "shell.obj" or "button_6.obj" or "dpi_+.obj" or "dpi_-.obj"))
        {
            Assert.Empty(ModelBindingMapper.GetMouseControlIds(shell.Info.InputBinding));
            Assert.Null(shell.Tag);
        }

        Assert.Equal(
            new[] { MouseControls.WheelUp, MouseControls.WheelDown },
            ModelBindingMapper.GetMouseControlIds("mouse:mouse_scroll_xy").ToArray());
        Assert.Equal(
            new[] { MouseControls.WheelLeft, MouseControls.WheelRight },
            ModelBindingMapper.GetMouseControlIds("mouse:mouse_hscroll").ToArray());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("mouse:")]
    [InlineData("mouse:unknown")]
    [InlineData("gamepad:b0")]
    [InlineData("keyboard:key_a")]
    public void MouseBindingMapper_RejectsUnknownOrNonMouseBindings(string? binding)
    {
        Assert.Empty(ModelBindingMapper.GetMouseControlIds(binding));
        Assert.Null(ModelBindingMapper.GetMouseControlId(binding));
    }

    [Fact]
    public void MouseInfo_JsonRootContainsCreditMetadata()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(MouseDirectory, "info.json")));
        var root = document.RootElement;

        Assert.Equal("CaptGalaxyStar", root.GetProperty("author").GetString());
        Assert.Equal("https://www.cgtrader.com/items/6950150/download-page", root.GetProperty("source").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("license").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("description").GetString()));
    }
}
