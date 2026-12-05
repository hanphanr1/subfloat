using Xunit;

namespace SubFloat.App.Tests.Design;

/// <summary>
/// Automated XAML token lint (SPEC §5.4 gate items 2, 3, 4 and 10) plus negative self-tests proving
/// the scanner catches every forbidden pattern.
/// </summary>
public sealed class XamlTokenLintTests
{
    [Fact]
    public void All_app_xaml_files_pass_token_and_motion_lint()
    {
        IReadOnlyList<string> violations = XamlTokenLinter.LintDirectory(DesignTestPaths.AppRoot);

        Assert.True(
            violations.Count == 0,
            "XAML token lint violations found:\n" + string.Join('\n', violations));
    }

    [Theory]
    [InlineData("<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Background='#18181B' />", "raw colour")]
    [InlineData("<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Background='Red' />", "raw colour")]
    [InlineData("<TextBlock xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' FontSize='14' />", "raw FontSize")]
    [InlineData("<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' CornerRadius='8' />", "raw CornerRadius")]
    [InlineData("<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Margin='8' />", "raw Margin")]
    [InlineData("<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Padding='16,8' />", "raw Padding")]
    [InlineData("<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' BorderThickness='1' />", "raw BorderThickness")]
    [InlineData("<DoubleAnimation xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Duration='0:0:0.15' To='1' />", "raw Duration")]
    public void Feature_xaml_with_raw_token_literals_is_rejected(string sampleXaml, string expectedFragment)
    {
        IReadOnlyList<string> violations = XamlTokenLinter.LintXaml(sampleXaml, "Features/Sample.xaml", isDesignFile: false);

        Assert.Contains(violations, v => v.Contains(expectedFragment, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'><CornerRadius x:Key='Radius.Bad'>12</CornerRadius></ResourceDictionary>", "not in {6, 8, 10, 16}")]
    [InlineData("<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' xmlns:sys='clr-namespace:System;assembly=mscorlib'><sys:Double x:Key='Space.Bad'>5</sys:Double></ResourceDictionary>", "4 px scale")]
    [InlineData("<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'><Thickness x:Key='Padding.Bad'>10,6</Thickness></ResourceDictionary>", "4 px scale")]
    [InlineData("<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'><Duration x:Key='Motion.TooSlow'>0:0:0.45</Duration></ResourceDictionary>", "> 300 ms")]
    [InlineData("<Storyboard xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><DoubleAnimation Storyboard.TargetProperty='Width' Duration='0:0:0.15' To='100' /></Storyboard>", "layout property")]
    [InlineData("<Storyboard xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><DoubleAnimation Storyboard.TargetProperty='Opacity' From='0' To='1' Duration='0:0:0.15' /></Storyboard>", "From")]
    [InlineData("<TextBlock xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Text='Live \U0001F534' />", "emoji")]
    public void Gate_rules_reject_invalid_radii_spacing_motion_and_emoji(string sampleXaml, string expectedFragment)
    {
        IReadOnlyList<string> violations = XamlTokenLinter.LintXaml(sampleXaml, "Design/Sample.xaml", isDesignFile: true);

        Assert.Contains(violations, v => v.Contains(expectedFragment, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Feature_xaml_using_resource_tokens_passes_lint()
    {
        const string validFeatureXaml = """
            <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    Background="{DynamicResource Brush.Surface}"
                    BorderBrush="{DynamicResource Brush.Border}"
                    BorderThickness="{StaticResource Border.Thickness.Hairline}"
                    CornerRadius="{StaticResource Radius.Card}"
                    Padding="{StaticResource Padding.Card}"
                    Margin="{StaticResource Margin.Bottom.16}">
              <TextBlock Foreground="{DynamicResource Brush.Foreground}"
                         FontSize="{StaticResource Type.Size.Sm}"
                         Text="SubFloat" />
            </Border>
            """;

        IReadOnlyList<string> violations = XamlTokenLinter.LintXaml(validFeatureXaml, "Features/Valid.xaml", isDesignFile: false);

        Assert.Empty(violations);
    }

    // All 15 negative probes (P01-P15): every probe must produce at least one violation in feature XAML.
    [Theory]
    [InlineData("P01", "<Grid xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'><Grid.Resources><Color x:Key='C'>#FF0000</Color></Grid.Resources></Grid>")]
    [InlineData("P02", "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><Border.Background><SolidColorBrush>#FF0000</SolidColorBrush></Border.Background></Border>")]
    [InlineData("P03", "<Grid xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' xmlns:sys='clr-namespace:System;assembly=System.Runtime'><Grid.Resources><sys:Double x:Key='F'>13</sys:Double></Grid.Resources><TextBlock FontSize='{StaticResource F}' /></Grid>")]
    [InlineData("P04", "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><Border.Background>#FF0000</Border.Background></Border>")]
    [InlineData("P05", "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Border'><Setter Property='Border.Background' Value='#FF0000' /></Style>")]
    [InlineData("P06", "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Border'><Setter Property='Border.CornerRadius' Value='12' /></Style>")]
    [InlineData("P07", "<TextBlock xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TextElement.FontSize='13' />")]
    [InlineData("P08", "<Storyboard xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Storyboard.TargetProperty='Width'><DoubleAnimation Duration='{StaticResource Motion.Duration.Press}' To='100' /></Storyboard>")]
    [InlineData("P09", "<TextBlock xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Text='Live &#x1F534;' />")]
    [InlineData("P10", "<TextBlock xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Text='VN \U0001F1FB\U0001F1F3' />")]
    [InlineData("P11", "<TextBlock xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Text='Star \u2B50' />")]
    [InlineData("P12", "<Path xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' StrokeThickness='3' />")]
    [InlineData("P13", "<DoubleAnimationUsingKeyFrames xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Storyboard.TargetProperty='Opacity'><LinearDoubleKeyFrame KeyTime='0:0:0.2' Value='1' /></DoubleAnimationUsingKeyFrames>")]
    [InlineData("P14", "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Border'><Setter Property='Background'><Setter.Value>#FF0000</Setter.Value></Setter></Style>")]
    [InlineData("P15", "<Grid xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><Grid.Resources><Thickness>5</Thickness></Grid.Resources></Grid>")]
    public void Feature_xaml_negative_probes_are_all_rejected(string probeId, string sampleXaml)
    {
        IReadOnlyList<string> violations = XamlTokenLinter.LintXaml(sampleXaml, $"Features/Probe_{probeId}.xaml", isDesignFile: false);

        Assert.True(
            violations.Count > 0,
            $"Negative probe {probeId} unexpectedly passed XamlTokenLinter with 0 violations.");
    }
}
