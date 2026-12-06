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
    // All 13 r2 negative probes (N01-N13): animation values, timeline timing, x:Static Brushes/Colors, scRGB, RadiusX/Y, property-element TargetProperty, BMP emoji.
    [InlineData("N01", "<Storyboard xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><ColorAnimation Storyboard.TargetProperty='(Border.Background).(SolidColorBrush.Color)' Duration='{StaticResource Motion.Duration.Press}' To='#FF0000' /></Storyboard>")]
    [InlineData("N02", "<ColorAnimationUsingKeyFrames xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Storyboard.TargetProperty='(Border.Background).(SolidColorBrush.Color)'><LinearColorKeyFrame KeyTime='{StaticResource Motion.Duration.Press}' Value='#FF0000' /></ColorAnimationUsingKeyFrames>")]
    [InlineData("N03", "<Storyboard xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><ThicknessAnimation Storyboard.TargetProperty='BorderThickness' Duration='{StaticResource Motion.Duration.Press}' To='3' /></Storyboard>")]
    [InlineData("N04", "<Storyboard xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><DoubleAnimation Storyboard.TargetProperty='FontSize' Duration='{StaticResource Motion.Duration.Press}' To='30' /></Storyboard>")]
    [InlineData("N05", "<Storyboard xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><DoubleAnimation Storyboard.TargetProperty='(FrameworkElement.LayoutTransform).(ScaleTransform.ScaleX)' Duration='{StaticResource Motion.Duration.Press}' To='1.1' /></Storyboard>")]
    [InlineData("N06", "<Storyboard xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><DoubleAnimation Storyboard.TargetProperty='Opacity' Duration='{StaticResource Motion.Duration.Press}' To='0.5' RepeatBehavior='Forever' AutoReverse='True' /></Storyboard>")]
    [InlineData("N07", "<Storyboard xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' SpeedRatio='0.05'><DoubleAnimation Storyboard.TargetProperty='Opacity' Duration='{StaticResource Motion.Duration.Press}' To='1' /></Storyboard>")]
    [InlineData("N08", "<Storyboard xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><DoubleAnimation Storyboard.TargetProperty='Opacity' Duration='{StaticResource Motion.Duration.Press}' BeginTime='0:0:2' To='1' /></Storyboard>")]
    [InlineData("N09", "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' Background='{x:Static Brushes.Red}' />")]
    [InlineData("N10", "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Background='sc#1,1,0,0' />")]
    [InlineData("N11", "<Rectangle xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' RadiusX='12' RadiusY='12' />")]
    [InlineData("N12", "<DoubleAnimation xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Duration='{StaticResource Motion.Duration.Press}' To='100'><Storyboard.TargetProperty>Width</Storyboard.TargetProperty></DoubleAnimation>")]
    [InlineData("N13", "<TextBlock xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Text='Box \u25FD' />")]
    public void Feature_xaml_negative_probes_are_all_rejected(string probeId, string sampleXaml)
    {
        IReadOnlyList<string> violations = XamlTokenLinter.LintXaml(sampleXaml, $"Features/Probe_{probeId}.xaml", isDesignFile: false);

        Assert.True(
            violations.Count > 0,
            $"Negative probe {probeId} unexpectedly passed XamlTokenLinter with 0 violations.");
    }

    [Fact]
    public void Design_xaml_rejects_unlisted_forever_repeat_behavior()
    {
        const string sample = """
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <Storyboard x:Key="Motion.Pulse">
                <DoubleAnimation Storyboard.TargetProperty="Opacity" Duration="0:0:0.15" To="0.5" RepeatBehavior="Forever" />
              </Storyboard>
            </ResourceDictionary>
            """;

        IReadOnlyList<string> violations = XamlTokenLinter.LintXaml(sample, "Design/Motion.xaml", isDesignFile: true);

        Assert.Contains(violations, v => v.Contains("RepeatBehavior", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("Checkmark", "<TextBlock xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Text='\u2713 Hoàn tất' />")]
    [InlineData("NestedStyleTemplateStoryboard", "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'><Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'><Border x:Name='B' Background='{DynamicResource Brush.Surface}' CornerRadius='{StaticResource Radius.Control}'><ContentPresenter /></Border><ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'><Trigger.EnterActions><BeginStoryboard><Storyboard><DoubleAnimation Storyboard.TargetName='B' Storyboard.TargetProperty='Opacity' Duration='{StaticResource Motion.Duration.Press}' To='0.9' /></Storyboard></BeginStoryboard></Trigger.EnterActions></Trigger></ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter></Style>")]
    [InlineData("KeyBinding", "<Grid xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><Grid.InputBindings><KeyBinding Key='C' Modifiers='Control+Alt' Command='{Binding ToggleCommand}' /></Grid.InputBindings></Grid>")]
    [InlineData("NullFocusVisual", "<TextBox xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' FocusVisualStyle='{x:Null}' />")]
    [InlineData("EnumsAndVietnamese", "<TextBlock xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TextWrapping='Wrap' TextTrimming='CharacterEllipsis' Text='Đang lắng nghe phụ đề tiếng Việt' />")]
    [InlineData("RenderTransformKeyFrame", "<DoubleAnimationUsingKeyFrames xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Storyboard.TargetProperty='(UIElement.RenderTransform).(TranslateTransform.Y)'><SplineDoubleKeyFrame KeyTime='{StaticResource Motion.Duration.CaptionEnter}' KeySpline='{StaticResource Motion.Spline.Enter}' Value='0' /></DoubleAnimationUsingKeyFrames>")]
    [InlineData("StoryboardTargetName", "<Storyboard xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><DoubleAnimation Storyboard.TargetName='Line1' Storyboard.TargetProperty='Opacity' Duration='{StaticResource Motion.Duration.CaptionExit}' To='0' /></Storyboard>")]
    [InlineData("DataTriggerTokenSetter", "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Border'><Style.Triggers><DataTrigger Binding='{Binding IsLive}' Value='True'><Setter Property='BorderBrush' Value='{DynamicResource Brush.Accent}' /></DataTrigger></Style.Triggers></Style>")]
    [InlineData("GridWidthHeight", "<Grid xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Width='240' Height='40' />")]
    [InlineData("ButtonContentText", "<Button xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Style='{StaticResource SubFloat.Button.Primary}' Content='Tải mô hình' />")]
    [InlineData("SystemColorsHighContrast", "<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' Background='{DynamicResource {x:Static SystemColors.WindowBrushKey}}' />")]
    [InlineData("V04_BooleanKeyFrame", "<BooleanAnimationUsingKeyFrames xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Storyboard.TargetProperty='IsHitTestVisible'><DiscreteBooleanKeyFrame KeyTime='{StaticResource Motion.Duration.Fast}' Value='False' /></BooleanAnimationUsingKeyFrames>")]
    public void Idiomatic_token_based_feature_xaml_produces_zero_false_positives(string caseName, string sampleXaml)
    {
        IReadOnlyList<string> violations = XamlTokenLinter.LintXaml(sampleXaml, $"Features/Valid_{caseName}.xaml", isDesignFile: false);

        Assert.True(
            violations.Count == 0,
            $"Valid feature XAML '{caseName}' unexpectedly failed lint:\n" + string.Join('\n', violations));
    }

    [Fact]
    public void Discrete_object_keyframe_with_raw_string_is_rejected_with_typed_value_hint()
    {
        const string v03 = "<ObjectAnimationUsingKeyFrames xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Storyboard.TargetProperty='Visibility'><DiscreteObjectKeyFrame KeyTime='{StaticResource Motion.Duration.Press}' Value='Collapsed' /></ObjectAnimationUsingKeyFrames>";

        IReadOnlyList<string> violations = XamlTokenLinter.LintXaml(v03, "Features/Probe_V03.xaml", isDesignFile: false);

        Assert.Contains(violations, v => v.Contains("{x:Static", StringComparison.Ordinal));
    }
}
