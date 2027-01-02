namespace Bread.Desktop.Tests;

using System.Reflection;
using System.Xml.Linq;
using Bread.Desktop.ViewModels;
using Bread.Desktop.Views;
using Bread.Desktop.Views.Pages;

/// <summary>
/// Locks the Integrations page AXAML against the design tokens and the view model contract
/// without loading the UI stack. Reads the snapshots copied next to the test assembly.
/// </summary>
public sealed class IntegrationsPageContractTests
{
    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace ShadUi = "clr-namespace:ShadUI;assembly=ShadUI";
    private static readonly XNamespace Controls = "clr-namespace:Bread.Desktop.Controls";

    private static readonly Lazy<XDocument> Page = new(() => Load("IntegrationsPage.axaml"), LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<XDocument> MainWindow = new(() => Load("MainWindow.axaml"), LazyThreadSafetyMode.ExecutionAndPublication);

    private static XDocument Load(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "UiSnapshot", fileName);
        Assert.True(File.Exists(path), $"UI snapshot not found at '{path}'.");
        return XDocument.Load(path);
    }

    private static XElement Root => Page.Value.Root!;

    private static IEnumerable<XElement> AllElements() => Root.DescendantsAndSelf();

    private static string? Attr(XElement element, string name) => (string?)element.Attribute(name);

    private static string LocalName(XElement element) => element.Name.LocalName;

    private static bool IsAvaloniaElement(XElement element, string localName) =>
        element.Name.Namespace == Avalonia && element.Name.LocalName == localName;

    private static IReadOnlyList<string> ElementClasses(XElement element) =>
        ((string?)element.Attribute("Classes") ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static bool HasClass(XElement element, string className) =>
        ElementClasses(element).Contains(className, StringComparer.Ordinal);

    /// <summary>
    /// Splits markup-extension arguments on top-level commas only: commas inside nested
    /// <c>{...}</c> extensions and inside quoted strings stay part of their argument.
    /// </summary>
    private static List<string> SplitTopLevelArguments(string inner)
    {
        var parts = new List<string>();
        var depth = 0;
        var quote = '\0';
        var start = 0;
        for (var index = 0; index < inner.Length; index++)
        {
            var ch = inner[index];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (ch is '\'' or '"')
            {
                quote = ch;
            }
            else if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                if (depth > 0)
                {
                    depth--;
                }
            }
            else if (ch == ',' && depth == 0)
            {
                parts.Add(inner[start..index]);
                start = index + 1;
            }
        }

        parts.Add(inner[start..]);
        return parts;
    }

    /// <summary>
    /// Returns the binding path of a <c>{Binding ...}</c> markup extension, or null when the
    /// attribute is not a binding. Empty string means a binding with no path of its own:
    /// bare <c>{Binding}</c> or only named arguments (<c>{Binding Mode=OneWay}</c>). The path
    /// is found wherever it appears: positional first argument or <c>Path=</c> named
    /// argument after any number of other named arguments. Converter parameters, string
    /// formats and relative sources are never returned as part of the path.
    /// </summary>
    private static string? TryGetBindingPath(string? attributeValue)
    {
        var value = attributeValue?.Trim();
        if (value is null
            || !value.StartsWith("{Binding", StringComparison.Ordinal)
            || !value.EndsWith("}", StringComparison.Ordinal))
        {
            return null;
        }

        var inner = value["{Binding".Length..^1].Trim();
        if (inner.Length == 0)
        {
            return string.Empty;
        }

        var arguments = SplitTopLevelArguments(inner).Select(argument => argument.Trim()).ToList();
        foreach (var argument in arguments)
        {
            if (argument.StartsWith("Path=", StringComparison.Ordinal))
            {
                return argument["Path=".Length..].Trim();
            }
        }

        // The first argument is the implicit path unless it is a named argument
        // (Mode=, Converter=, RelativeSource=, ...).
        var first = arguments[0];
        return first.Length > 0 && !first.Contains('=') ? first : string.Empty;
    }

    private static string NormalizePath(string path) =>
        path.StartsWith("DataContext.", StringComparison.Ordinal)
            ? path["DataContext.".Length..]
            : path;

    private static IEnumerable<(XElement Element, XAttribute Attribute, string Path)> BindingPaths(XDocument document)
    {
        foreach (var element in document.Root!.DescendantsAndSelf())
        {
            foreach (var attribute in element.Attributes())
            {
                var path = TryGetBindingPath(attribute.Value);
                if (path is not null)
                {
                    yield return (element, attribute, path);
                }
            }
        }
    }

    private static IEnumerable<(XElement Element, XAttribute Attribute, string Path)> BindingPaths() =>
        BindingPaths(Page.Value);

    private static void AssertBinding(string expectedPath)
    {
        var found = BindingPaths().Any(binding =>
            string.Equals(NormalizePath(binding.Path), expectedPath, StringComparison.Ordinal));
        Assert.True(found, $"Expected a binding whose path is exactly '{expectedPath}'.");
    }

    private static bool HasPublicMember(Type type, string name) =>
        type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance) is not null;

    private sealed record BindingValidation(int PageBindings, int ItemBindings, IReadOnlyList<string> Errors);

    /// <summary>
    /// Walks every binding in <paramref name="document"/> and reports each one that does not
    /// resolve: page bindings must start from <c>Integrations.</c> and name a real member of
    /// <see cref="IntegrationsViewModel"/>; item-template bindings must name a real member of
    /// the item view model for their ItemsControl source, except the explicit
    /// <c>DataContext.Integrations.&lt;Member&gt;</c> escape for row commands. A binding
    /// without a path is only allowed on <c>CommandParameter</c> inside an item template.
    /// </summary>
    private static BindingValidation ValidatePageBindings(XDocument document)
    {
        var errors = new List<string>();
        var pageBindings = 0;
        var itemBindings = 0;

        foreach (var (element, attribute, rawPath) in BindingPaths(document))
        {
            var path = NormalizePath(rawPath);
            var template = element.Ancestors(Avalonia + "DataTemplate").FirstOrDefault();
            if (path.Length == 0)
            {
                if (attribute.Name.LocalName != "CommandParameter" || template is null)
                {
                    errors.Add(
                        $"Binding on '{attribute.Name.LocalName}' of '{element.Name.LocalName}' has no path; "
                        + "only CommandParameter=\"{Binding}\" inside an item template may omit it.");
                }

                continue;
            }

            var root = path.Split('.')[0];
            if (template is null)
            {
                if (!path.StartsWith("Integrations.", StringComparison.Ordinal))
                {
                    errors.Add($"Page binding '{rawPath}' must start from the Integrations view model.");
                    continue;
                }

                var member = path["Integrations.".Length..].Split('.')[0];
                if (!HasPublicMember(typeof(IntegrationsViewModel), member))
                {
                    errors.Add($"Binding '{rawPath}' refers to unknown member '{member}' on {nameof(IntegrationsViewModel)}.");
                    continue;
                }

                pageBindings++;
                continue;
            }

            // A template binding is item-scoped: the data context inside the template is the
            // item. The one explicit way out is DataContext.Integrations.<Member>, which
            // reaches the window view model for the row commands.
            if (path.StartsWith("Integrations.", StringComparison.Ordinal))
            {
                if (!rawPath.StartsWith("DataContext.Integrations.", StringComparison.Ordinal))
                {
                    errors.Add($"Item template binding '{rawPath}' must reach the view model through DataContext.Integrations.<Member>.");
                    continue;
                }

                var member = path["Integrations.".Length..].Split('.')[0];
                if (!HasPublicMember(typeof(IntegrationsViewModel), member))
                {
                    errors.Add($"Binding '{rawPath}' refers to unknown member '{member}' on {nameof(IntegrationsViewModel)}.");
                    continue;
                }

                pageBindings++;
                continue;
            }

            var itemsControl = template.Ancestors(Avalonia + "ItemsControl").FirstOrDefault();
            if (itemsControl is null)
            {
                errors.Add($"Item template binding '{rawPath}' has no enclosing ItemsControl.");
                continue;
            }

            var source = TryGetBindingPath(Attr(itemsControl, "ItemsSource"));
            Type? itemType = source switch
            {
                "Integrations.ConnectedClients" => typeof(IntegrationConnectionItemViewModel),
                "Integrations.PendingRequests" => typeof(IntegrationPendingItemViewModel),
                "Integrations.Grants" => typeof(IntegrationGrantItemViewModel),
                _ => null,
            };
            if (itemType is null)
            {
                errors.Add($"Template binding '{rawPath}' sits in an ItemsControl whose source '{source}' is not a known item collection.");
                continue;
            }

            if (!HasPublicMember(itemType, root))
            {
                errors.Add($"Binding '{rawPath}' refers to unknown member '{root}' on {itemType.Name}.");
                continue;
            }

            itemBindings++;
        }

        return new BindingValidation(pageBindings, itemBindings, errors);
    }

    private static XDocument ParseXaml(string xaml) => XDocument.Parse(xaml);

    [Fact]
    public void Page_IsAUserControlWithCentredPageColumn()
    {
        Assert.Equal("UserControl", LocalName(Root));
        Assert.Equal("Bread.Desktop.Views.Pages.IntegrationsPage", (string?)Root.Attribute(Xaml + "Class"));

        var grid = Root.Elements(Avalonia + "Grid").Single();
        Assert.Equal("{StaticResource PageContentPadding}", Attr(grid, "Margin"));
        Assert.Equal("{StaticResource PageContentMaxWidth}", Attr(grid, "MaxWidth"));
        Assert.Equal("Stretch", Attr(grid, "HorizontalAlignment"));
    }

    [Fact]
    public void Header_BindsTitleAndSubtitleStyles()
    {
        var title = AllElements().Single(element =>
            IsAvaloniaElement(element, "TextBlock")
            && HasClass(element, "PageTitleText"));
        Assert.Equal("Integrations", Attr(title, "Text"));

        var subtitle = AllElements().Single(element =>
            IsAvaloniaElement(element, "TextBlock")
            && HasClass(element, "PageSubtitleText"));
        Assert.Contains("named-pipe", Attr(subtitle, "Text"));
    }

    [Theory]
    [InlineData("Integrations.StateText")]
    [InlineData("Integrations.StateDetail")]
    [InlineData("Integrations.StatusSeverity")]
    [InlineData("Integrations.PipeName")]
    [InlineData("Integrations.ProtocolVersionText")]
    [InlineData("Integrations.TargetSlotText")]
    [InlineData("Integrations.ToggleBridgeText")]
    [InlineData("Integrations.ToggleBridgeCommand")]
    [InlineData("Integrations.CopyPipeNameCommand")]
    [InlineData("Integrations.OpenIntegrationsDocsCommand")]
    [InlineData("Integrations.TargetProcess")]
    [InlineData("Integrations.CanEditTargetProcess")]
    [InlineData("Integrations.SaveTargetProcessCommand")]
    [InlineData("Integrations.AutoStart")]
    [InlineData("Integrations.CanEditAutoStart")]
    [InlineData("Integrations.ConnectedClients")]
    [InlineData("Integrations.ConnectionsEmptyText")]
    [InlineData("Integrations.HasConnections")]
    [InlineData("Integrations.PendingRequests")]
    [InlineData("Integrations.PendingEmptyText")]
    [InlineData("Integrations.HasPendingRequests")]
    [InlineData("Integrations.ApproveCommand")]
    [InlineData("Integrations.DenyCommand")]
    [InlineData("Integrations.Grants")]
    [InlineData("Integrations.GrantsEmptyText")]
    [InlineData("Integrations.HasGrants")]
    [InlineData("Integrations.RevokeCommand")]
    [InlineData("Integrations.ConnectedClientsText")]
    [InlineData("Integrations.AppliedClientsText")]
    [InlineData("Integrations.PendingCountText")]
    [InlineData("Integrations.GrantCountText")]
    [InlineData("Integrations.GateStatusText")]
    [InlineData("Integrations.AcceptedText")]
    [InlineData("Integrations.CoalescedText")]
    [InlineData("Integrations.RejectedText")]
    [InlineData("Integrations.ExpiredLeasesText")]
    [InlineData("Integrations.ApprovalsGrantedText")]
    [InlineData("Integrations.ApprovalsDeniedText")]
    [InlineData("Integrations.LastErrorText")]
    [InlineData("Integrations.HasError")]
    public void Page_BindsViewModelContract(string path)
    {
        AssertBinding(path);
    }

    [Fact]
    public void AllBindings_ResolveToRealViewModelMembers()
    {
        var result = ValidatePageBindings(Page.Value);

        Assert.Empty(result.Errors);
        Assert.True(result.PageBindings >= 30, $"Expected at least 30 page-level bindings, found {result.PageBindings}.");
        Assert.True(result.ItemBindings >= 8, $"Expected at least 8 item-template bindings, found {result.ItemBindings}.");
    }

    [Theory]
    [InlineData("Integrations.StateText", "Integrations.StateText")]
    [InlineData("Mode=OneWay, Path=Integrations.StateText", "Integrations.StateText")]
    [InlineData("Path=Integrations.StateText, Mode=OneWay", "Integrations.StateText")]
    [InlineData("Mode=OneWay, Path=DataContext.Integrations.RevokeCommand, Converter={StaticResource X}", "Integrations.RevokeCommand")]
    [InlineData("Integrations.StateText, StringFormat='{}{0} - {1}'", "Integrations.StateText")]
    [InlineData("RelativeSource={RelativeSource AncestorType={x:Type Window}}, Path=Integrations.ApproveCommand", "Integrations.ApproveCommand")]
    public void BindingPathParser_FindsThePathInAnyNamedArgumentOrder(string attributeValue, string expectedPath)
    {
        Assert.Equal(expectedPath, NormalizePath(TryGetBindingPath("{Binding " + attributeValue + "}")!));
    }

    [Theory]
    [InlineData("{Binding}")]
    [InlineData("{Binding Mode=OneWay}")]
    [InlineData("{Binding Converter={StaticResource X}}")]
    public void BindingPathParser_ReportsNoPathWhenNoneIsPresent(string attributeValue)
    {
        Assert.Equal(string.Empty, TryGetBindingPath(attributeValue));
    }

    [Fact]
    public void BindingPathParser_IgnoresNonBindingAttributes()
    {
        Assert.Null(TryGetBindingPath("{StaticResource PageTitleText}"));
        Assert.Null(TryGetBindingPath("plain text mentioning Integrations.StateText"));
        Assert.Null(TryGetBindingPath("Integrations.StateText"));
    }

    [Fact]
    public void Validator_ReportsTypoTemplateBindingBehindNamedArgumentFirst()
    {
        var doc = ParseXaml("""
            <UserControl xmlns="https://github.com/avaloniaui">
              <ItemsControl ItemsSource="{Binding Integrations.PendingRequests}">
                <ItemsControl.ItemTemplate>
                  <DataTemplate>
                    <TextBlock Text="{Binding Mode=OneWay, Path=RequestedAtTextTypo}" />
                  </DataTemplate>
                </ItemsControl.ItemTemplate>
              </ItemsControl>
            </UserControl>
            """);

        var result = ValidatePageBindings(doc);

        Assert.Contains(result.Errors, error => error.Contains("RequestedAtTextTypo", StringComparison.Ordinal));
        Assert.Contains(result.Errors, error => error.Contains(nameof(IntegrationPendingItemViewModel), StringComparison.Ordinal));
    }

    [Fact]
    public void Validator_ReportsTypoPageBinding()
    {
        var doc = ParseXaml("""
            <UserControl xmlns="https://github.com/avaloniaui">
              <TextBlock Text="{Binding Integrations.StateTextTypo}" />
            </UserControl>
            """);

        var result = ValidatePageBindings(doc);

        Assert.Contains(result.Errors, error => error.Contains("StateTextTypo", StringComparison.Ordinal));
        Assert.Contains(result.Errors, error => error.Contains(nameof(IntegrationsViewModel), StringComparison.Ordinal));
    }

    [Fact]
    public void Validator_ReportsBareBindingOutsideCommandParameterAndOutsideTemplate()
    {
        var outsideTemplate = ParseXaml("""
            <UserControl xmlns="https://github.com/avaloniaui">
              <TextBlock Text="{Binding}" />
            </UserControl>
            """);
        Assert.NotEmpty(ValidatePageBindings(outsideTemplate).Errors);

        var wrongAttribute = ParseXaml("""
            <UserControl xmlns="https://github.com/avaloniaui">
              <ItemsControl ItemsSource="{Binding Integrations.Grants}">
                <ItemsControl.ItemTemplate>
                  <DataTemplate>
                    <TextBlock Text="{Binding Mode=OneWay}" />
                  </DataTemplate>
                </ItemsControl.ItemTemplate>
              </ItemsControl>
            </UserControl>
            """);
        Assert.NotEmpty(ValidatePageBindings(wrongAttribute).Errors);

        var valid = ParseXaml("""
            <UserControl xmlns="https://github.com/avaloniaui">
              <ItemsControl ItemsSource="{Binding Integrations.Grants}">
                <ItemsControl.ItemTemplate>
                  <DataTemplate>
                    <Button Command="{Binding DataContext.Integrations.RevokeCommand}" CommandParameter="{Binding}" />
                  </DataTemplate>
                </ItemsControl.ItemTemplate>
              </ItemsControl>
            </UserControl>
            """);
        Assert.Empty(ValidatePageBindings(valid).Errors);
    }

    [Fact]
    public void Page_HasNoClickHandlersOrCodeBehindBehaviours()
    {
        foreach (var element in AllElements())
        {
            Assert.DoesNotContain(element.Attributes(), attribute => attribute.Name.LocalName == "Click");
        }
    }

    [Fact]
    public void Styles_UseSharedClassesOnTheRightTargets()
    {
        var textClasses = new HashSet<string>
        {
            "PageTitleText", "PageSubtitleText", "SectionTitleText", "SectionBodyText", "CaptionText",
            "FieldLabel", "MonoText", "MetricLabel", "MetricValue", "EmptyState", "InlineEmptyState",
            "StatusPillText",
        };

        foreach (var element in AllElements())
        {
            foreach (var cssClass in ElementClasses(element))
            {
                if (textClasses.Contains(cssClass))
                {
                    Assert.True(
                        IsAvaloniaElement(element, "TextBlock"),
                        $"Text class '{cssClass}' must only be applied to TextBlock, found on '{LocalName(element)}'.");
                }

                if (cssClass == "SectionCard" || cssClass == "SectionDivider")
                {
                    Assert.Equal("Border", LocalName(element));
                }

                if (cssClass == "PageHeader" || cssClass == "ActionRow")
                {
                    Assert.Equal("StackPanel", LocalName(element));
                }

                if (cssClass is "StatusDot" or "StatusPill" or "Badge")
                {
                    Assert.True(
                        LocalName(element) is "Ellipse" or "Border",
                        $"Class '{cssClass}' must only be applied to Ellipse or Border, found on '{LocalName(element)}'.");
                }
            }

            Assert.Null(Attr(element, "Style"));
        }
    }

    [Fact]
    public void Buttons_UseSharedClassesAndRealCommands()
    {
        var buttons = AllElements().Where(element => IsAvaloniaElement(element, "Button")).ToList();
        Assert.NotEmpty(buttons);

        var allowed = new HashSet<string> { "Primary", "Secondary", "Destructive", "Outline" };
        foreach (var button in buttons)
        {
            Assert.True(
                ElementClasses(button).Any(allowed.Contains),
                $"Button '{Attr(button, "Content")}' must use a ShadUI button variant class, found '{Attr(button, "Classes")}'.");
            var command = Attr(button, "Command");
            Assert.True(
                command is not null && command.Contains("Command", StringComparison.Ordinal),
                $"Button '{Attr(button, "Content")}' must bind a command.");
        }

        var primaryCount = buttons.Count(button => HasClass(button, "Primary"));
        Assert.True(primaryCount >= 2, "Expected the bridge toggle and per-request Approve to use the primary class.");
    }

    [Fact]
    public void Inputs_AreBoundAndLabelled()
    {
        var textBox = Assert.Single(AllElements(), element => element.Name == Avalonia + "TextBox");
        Assert.Contains("Integrations.TargetProcess", Attr(textBox, "Text"));
        Assert.Equal("{Binding Integrations.CanEditTargetProcess}", Attr(textBox, "IsEnabled"));
        Assert.False(string.IsNullOrWhiteSpace(Attr(textBox, "AutomationProperties.Name")));

        var checkBox = Assert.Single(AllElements(), element => element.Name == Avalonia + "CheckBox");
        Assert.Contains("Integrations.AutoStart", Attr(checkBox, "IsChecked"));
        Assert.Equal("{Binding Integrations.CanEditAutoStart}", Attr(checkBox, "IsEnabled"));
        Assert.False(string.IsNullOrWhiteSpace(Attr(checkBox, "AutomationProperties.Name")));
        Assert.NotNull(checkBox.Element(Avalonia + "TextBlock"));
    }

    [Fact]
    public void Colours_UseDynamicThemeBrushesOnly()
    {
        foreach (var element in AllElements())
        {
            foreach (var attribute in element.Attributes())
            {
                var local = attribute.Name.LocalName;
                if (local is not ("Foreground" or "Background" or "Fill" or "BorderBrush"))
                {
                    continue;
                }

                Assert.StartsWith("{DynamicResource ", attribute.Value, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void Page_HasNoInlineStyleOverridesOfCardChrome()
    {
        foreach (var element in AllElements())
        {
            if (element.Name == Avalonia + "Border")
            {
                Assert.Null(Attr(element, "Background"));
            }
        }
    }

    [Fact]
    public void ShellNavigation_ResolvesIntegrationsPage()
    {
        Assert.Equal("Integrations", ShellNavigation.Integrations);
        Assert.True(ShellNavigation.TryResolve("Integrations", out var pageType));
        Assert.Equal(typeof(IntegrationsPage), pageType);
    }

    [Fact]
    public void MainWindow_NavigationListsIntegrationsBetweenMaskingAndDiagnostics()
    {
        var items = MainWindow.Value.Descendants(ShadUi + "SidebarItem").ToList();
        var names = items.Select(item => Attr(item, "Content")).ToList();
        var maskingIndex = names.IndexOf("Masking");
        var integrationsIndex = names.IndexOf("Integrations");
        var diagnosticsIndex = names.IndexOf("Diagnostics");

        Assert.True(maskingIndex >= 0, "Masking navigation item not found.");
        Assert.True(integrationsIndex == maskingIndex + 1, "Integrations must follow Masking in the navigation list.");
        Assert.True(diagnosticsIndex == integrationsIndex + 1, "Integrations must precede Diagnostics in the navigation list.");

        var item = items[integrationsIndex];
        Assert.Equal("Integrations", Attr(item, "Tag"));
        Assert.Null(Attr(item, "IsVisible"));
        var icon = Assert.Single(item.Descendants(Controls + "SymbolIcon"));
        Assert.Equal("PlugConnected24", Attr(icon, "Symbol"));
    }
}
