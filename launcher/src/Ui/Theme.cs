using System;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;

namespace AkvrLauncher
{
    /// <summary>
    /// The look: dark gunmetal, thin cyan HUD lines, angular cut corners, Bahnschrift (ships with Windows 10+).
    /// Original art only (no game logos). Templates are XAML text parsed at start, so the build needs no XAML compiler.
    /// </summary>
    internal static class Theme
    {
        public static readonly Color Bg0 = C("#05070A"), Bg1 = C("#0A0E13"), Panel = C("#0D1319"), PanelHi = C("#121A22"),
            Line = C("#1C2832"), LineHi = C("#2A3B48"), Accent = C("#3EC6FF"), AccentLight = C("#9BE3FF"), AccentDeep = C("#0B3446"),
            Text = C("#DCE6EC"), TextDim = C("#8797A3"), TextFaint = C("#4E5C67"),
            Good = C("#45D483"), Warn = C("#F4B740"), Bad = C("#FF4F5E");

        public static Brush B(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        public static Brush B(Color c, double opacity) { var b = new SolidColorBrush(c) { Opacity = opacity }; b.Freeze(); return b; }
        static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);

        public static readonly FontFamily Display = new FontFamily("Bahnschrift, Segoe UI");
        public static readonly FontFamily Body = new FontFamily("Segoe UI");
        public static readonly FontFamily Mono = new FontFamily("Cascadia Mono, Consolas");

        public static Brush StateBrush(CheckState s)
        {
            switch (s)
            {
                case CheckState.Ok: return B(Good);
                case CheckState.Warn: return B(Warn);
                case CheckState.Fail: return B(Bad);
                case CheckState.Busy: return B(Accent);
                default: return B(Accent);
            }
        }

        public static void Load(Application app)
        {
            var rd = (ResourceDictionary)XamlReader.Parse(Xaml);
            app.Resources.MergedDictionaries.Add(rd);
        }

        public static Style Style(string key) => (Style)Application.Current.FindResource(key);

        const string Xaml = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
                    xmlns:l='clr-namespace:AkvrLauncher;assembly=AKVR-Launcher'>
  <SolidColorBrush x:Key='Bg0' Color='#05070A'/>
  <SolidColorBrush x:Key='Bg1' Color='#0A0E13'/>
  <SolidColorBrush x:Key='Panel' Color='#0D1319'/>
  <SolidColorBrush x:Key='PanelHi' Color='#121A22'/>
  <SolidColorBrush x:Key='Line' Color='#1C2832'/>
  <SolidColorBrush x:Key='LineHi' Color='#2A3B48'/>
  <SolidColorBrush x:Key='Accent' Color='#3EC6FF'/>
  <SolidColorBrush x:Key='AccentLight' Color='#9BE3FF'/>
  <SolidColorBrush x:Key='AccentDeep' Color='#0B3446'/>
  <SolidColorBrush x:Key='Text' Color='#DCE6EC'/>
  <SolidColorBrush x:Key='TextDim' Color='#8797A3'/>
  <SolidColorBrush x:Key='TextFaint' Color='#4E5C67'/>
  <SolidColorBrush x:Key='Bad' Color='#FF4F5E'/>
  <FontFamily x:Key='Display'>Bahnschrift, Segoe UI</FontFamily>

  <!-- Buttons: chamfered HUD plates -->
  <ControlTemplate x:Key='HudButtonTemplate' TargetType='Button'>
    <l:Chamfer x:Name='bg' Fill='{TemplateBinding Background}' Stroke='{TemplateBinding BorderBrush}' StrokeThickness='1' Cut='7' SnapsToDevicePixels='True'>
      <ContentPresenter Margin='{TemplateBinding Padding}' HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}'
                        VerticalAlignment='{TemplateBinding VerticalContentAlignment}' RecognizesAccessKey='True'/>
    </l:Chamfer>
  </ControlTemplate>

  <Style x:Key='HudButton' TargetType='Button'>
    <Setter Property='Template' Value='{StaticResource HudButtonTemplate}'/>
    <Setter Property='Background' Value='#0F1820'/>
    <Setter Property='BorderBrush' Value='#2A3B48'/>
    <Setter Property='Foreground' Value='#DCE6EC'/>
    <Setter Property='FontFamily' Value='{StaticResource Display}'/>
    <Setter Property='FontWeight' Value='SemiBold'/>
    <Setter Property='FontSize' Value='13'/>
    <Setter Property='Padding' Value='14,6'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='HorizontalContentAlignment' Value='Center'/>
    <Setter Property='VerticalContentAlignment' Value='Center'/>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
    <Style.Triggers>
      <Trigger Property='IsMouseOver' Value='True'>
        <Setter Property='Background' Value='#14222C'/>
        <Setter Property='BorderBrush' Value='#3EC6FF'/>
      </Trigger>
      <Trigger Property='IsKeyboardFocused' Value='True'>
        <Setter Property='BorderBrush' Value='#3EC6FF'/>
      </Trigger>
      <Trigger Property='IsPressed' Value='True'>
        <Setter Property='Background' Value='#0B3446'/>
      </Trigger>
      <Trigger Property='IsEnabled' Value='False'>
        <Setter Property='Opacity' Value='0.35'/>
      </Trigger>
    </Style.Triggers>
  </Style>

  <Style x:Key='HudButtonSmall' TargetType='Button' BasedOn='{StaticResource HudButton}'>
    <Setter Property='FontSize' Value='12'/>
    <Setter Property='Padding' Value='10,3'/>
    <Setter Property='MinWidth' Value='64'/>
  </Style>

  <Style x:Key='HudButtonPrimary' TargetType='Button' BasedOn='{StaticResource HudButton}'>
    <Setter Property='Background'>
      <Setter.Value>
        <LinearGradientBrush StartPoint='0,0' EndPoint='0,1'>
          <GradientStop Color='#5CD2FF' Offset='0'/>
          <GradientStop Color='#1FA6E0' Offset='1'/>
        </LinearGradientBrush>
      </Setter.Value>
    </Setter>
    <Setter Property='BorderBrush' Value='#9BE3FF'/>
    <Setter Property='Foreground' Value='#03121A'/>
    <Setter Property='FontWeight' Value='Bold'/>
    <Style.Triggers>
      <Trigger Property='IsMouseOver' Value='True'>
        <Setter Property='Background'>
          <Setter.Value>
            <LinearGradientBrush StartPoint='0,0' EndPoint='0,1'>
              <GradientStop Color='#8FE1FF' Offset='0'/>
              <GradientStop Color='#3EC6FF' Offset='1'/>
            </LinearGradientBrush>
          </Setter.Value>
        </Setter>
        <Setter Property='BorderBrush' Value='#FFFFFF'/>
      </Trigger>
      <Trigger Property='IsPressed' Value='True'>
        <Setter Property='Background' Value='#1A8CC0'/>
      </Trigger>
      <Trigger Property='IsEnabled' Value='False'>
        <Setter Property='Background' Value='#16222B'/>
        <Setter Property='BorderBrush' Value='#2A3B48'/>
        <Setter Property='Foreground' Value='#4E5C67'/>
        <Setter Property='Opacity' Value='1'/>
      </Trigger>
    </Style.Triggers>
  </Style>

  <Style x:Key='HudButtonDanger' TargetType='Button' BasedOn='{StaticResource HudButton}'>
    <Setter Property='BorderBrush' Value='#6A2A31'/>
    <Setter Property='Foreground' Value='#FF8A94'/>
    <Style.Triggers>
      <Trigger Property='IsMouseOver' Value='True'>
        <Setter Property='BorderBrush' Value='#FF4F5E'/>
        <Setter Property='Background' Value='#2A1216'/>
      </Trigger>
    </Style.Triggers>
  </Style>

  <!-- Left navigation -->
  <Style x:Key='NavButton' TargetType='Button'>
    <Setter Property='Foreground' Value='#8797A3'/>
    <Setter Property='Background' Value='Transparent'/>
    <Setter Property='FontFamily' Value='{StaticResource Display}'/>
    <Setter Property='FontSize' Value='15'/>
    <Setter Property='FontWeight' Value='SemiBold'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
    <Setter Property='Height' Value='46'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='Button'>
          <Grid Background='{TemplateBinding Background}'>
            <Border x:Name='bar' Width='3' HorizontalAlignment='Left' Background='#3EC6FF' Visibility='Collapsed'/>
            <ContentPresenter Margin='22,0,10,0' VerticalAlignment='Center'/>
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property='Tag' Value='sel'>
              <Setter TargetName='bar' Property='Visibility' Value='Visible'/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
    <Style.Triggers>
      <Trigger Property='IsMouseOver' Value='True'>
        <Setter Property='Foreground' Value='#DCE6EC'/>
        <Setter Property='Background' Value='#0E151C'/>
      </Trigger>
      <Trigger Property='Tag' Value='sel'>
        <Setter Property='Foreground' Value='#FFFFFF'/>
        <Setter Property='Background'>
          <Setter.Value>
            <LinearGradientBrush StartPoint='0,0' EndPoint='1,0'>
              <GradientStop Color='#1A3EC6FF' Offset='0'/>
              <GradientStop Color='#003EC6FF' Offset='1'/>
            </LinearGradientBrush>
          </Setter.Value>
        </Setter>
      </Trigger>
    </Style.Triggers>
  </Style>

  <!-- Caption buttons -->
  <Style x:Key='CaptionButton' TargetType='Button'>
    <Setter Property='Foreground' Value='#8797A3'/>
    <Setter Property='Background' Value='Transparent'/>
    <Setter Property='Width' Value='44'/>
    <Setter Property='Height' Value='32'/>
    <Setter Property='FontSize' Value='11'/>
    <Setter Property='FontFamily' Value='Segoe MDL2 Assets, Segoe UI Symbol'/>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='Button'>
          <Border Background='{TemplateBinding Background}'>
            <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
          </Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
    <Style.Triggers>
      <Trigger Property='IsMouseOver' Value='True'>
        <Setter Property='Background' Value='#16212A'/>
        <Setter Property='Foreground' Value='#FFFFFF'/>
      </Trigger>
    </Style.Triggers>
  </Style>
  <Style x:Key='CaptionClose' TargetType='Button' BasedOn='{StaticResource CaptionButton}'>
    <Style.Triggers>
      <Trigger Property='IsMouseOver' Value='True'>
        <Setter Property='Background' Value='#C42B39'/>
        <Setter Property='Foreground' Value='#FFFFFF'/>
      </Trigger>
    </Style.Triggers>
  </Style>

  <!-- Segmented choice (RadioButton) -->
  <Style x:Key='Choice' TargetType='RadioButton'>
    <Setter Property='Foreground' Value='#8797A3'/>
    <Setter Property='Background' Value='#0D1319'/>
    <Setter Property='BorderBrush' Value='#2A3B48'/>
    <Setter Property='FontFamily' Value='{StaticResource Display}'/>
    <Setter Property='FontSize' Value='12.5'/>
    <Setter Property='FontWeight' Value='SemiBold'/>
    <Setter Property='Padding' Value='12,6'/>
    <Setter Property='Margin' Value='0,0,6,6'/>
    <Setter Property='HorizontalContentAlignment' Value='Center'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='RadioButton'>
          <l:Chamfer Fill='{TemplateBinding Background}' Stroke='{TemplateBinding BorderBrush}' StrokeThickness='1' Cut='5'>
            <ContentPresenter Margin='{TemplateBinding Padding}' HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalAlignment='Center'/>
          </l:Chamfer>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
    <Style.Triggers>
      <Trigger Property='IsMouseOver' Value='True'>
        <Setter Property='Foreground' Value='#DCE6EC'/>
        <Setter Property='BorderBrush' Value='#3E5566'/>
      </Trigger>
      <Trigger Property='IsChecked' Value='True'>
        <Setter Property='Foreground' Value='#FFFFFF'/>
        <Setter Property='Background' Value='#0B3446'/>
        <Setter Property='BorderBrush' Value='#3EC6FF'/>
      </Trigger>
      <Trigger Property='IsEnabled' Value='False'>
        <Setter Property='Opacity' Value='0.4'/>
      </Trigger>
    </Style.Triggers>
  </Style>

  <!-- On/off switch (CheckBox) -->
  <Style x:Key='Switch' TargetType='CheckBox'>
    <Setter Property='Foreground' Value='#DCE6EC'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='CheckBox'>
          <Grid Background='Transparent'>
            <Grid.ColumnDefinitions>
              <ColumnDefinition Width='Auto'/>
              <ColumnDefinition Width='*'/>
            </Grid.ColumnDefinitions>
            <Border x:Name='track' Width='38' Height='18' Background='#0A0F14' BorderBrush='#2A3B48' BorderThickness='1' VerticalAlignment='Top' Margin='0,2,12,0'>
              <Border x:Name='knob' Width='12' Height='10' Background='#4E5C67' HorizontalAlignment='Left' Margin='3,0'/>
            </Border>
            <ContentPresenter Grid.Column='1' VerticalAlignment='Top'/>
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property='IsChecked' Value='True'>
              <Setter TargetName='knob' Property='HorizontalAlignment' Value='Right'/>
              <Setter TargetName='knob' Property='Background' Value='#3EC6FF'/>
              <Setter TargetName='track' Property='BorderBrush' Value='#3EC6FF'/>
              <Setter TargetName='track' Property='Background' Value='#0B3446'/>
            </Trigger>
            <Trigger Property='IsMouseOver' Value='True'>
              <Setter TargetName='track' Property='BorderBrush' Value='#9BE3FF'/>
            </Trigger>
            <Trigger Property='IsEnabled' Value='False'>
              <Setter Property='Opacity' Value='0.4'/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <!-- Slider -->
  <Style x:Key='SliderRepeat' TargetType='RepeatButton'>
    <Setter Property='Focusable' Value='False'/>
    <Setter Property='IsTabStop' Value='False'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='RepeatButton'>
          <Border Background='Transparent'>
            <Border Height='3' Background='{TemplateBinding Background}' VerticalAlignment='Center'/>
          </Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key='HudSlider' TargetType='Slider'>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='Slider'>
          <Grid Height='24'>
            <Track x:Name='PART_Track'>
              <Track.DecreaseRepeatButton>
                <RepeatButton Style='{StaticResource SliderRepeat}' Background='#3EC6FF' Command='Slider.DecreaseLarge'/>
              </Track.DecreaseRepeatButton>
              <Track.IncreaseRepeatButton>
                <RepeatButton Style='{StaticResource SliderRepeat}' Background='#2A3B48' Command='Slider.IncreaseLarge'/>
              </Track.IncreaseRepeatButton>
              <Track.Thumb>
                <Thumb>
                  <Thumb.Template>
                    <ControlTemplate TargetType='Thumb'>
                      <Border Width='10' Height='20' Background='#DCE6EC' BorderBrush='#3EC6FF' BorderThickness='1'/>
                    </ControlTemplate>
                  </Thumb.Template>
                </Thumb>
              </Track.Thumb>
            </Track>
          </Grid>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <!-- Text boxes -->
  <Style TargetType='TextBox'>
    <Setter Property='Background' Value='#080C10'/>
    <Setter Property='Foreground' Value='#DCE6EC'/>
    <Setter Property='BorderBrush' Value='#2A3B48'/>
    <Setter Property='CaretBrush' Value='#3EC6FF'/>
    <Setter Property='SelectionBrush' Value='#3EC6FF'/>
    <Setter Property='Padding' Value='6,4'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='TextBox'>
          <Border x:Name='b' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='1'>
            <ScrollViewer x:Name='PART_ContentHost' Margin='{TemplateBinding Padding}'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsKeyboardFocused' Value='True'>
              <Setter TargetName='b' Property='BorderBrush' Value='#3EC6FF'/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <!-- List items (log sources, reports, packages) -->
  <Style x:Key='HudListItem' TargetType='ListBoxItem'>
    <Setter Property='Foreground' Value='#DCE6EC'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ListBoxItem'>
          <Border x:Name='b' Background='Transparent' BorderBrush='Transparent' BorderThickness='2,0,0,0' Padding='10,6'>
            <ContentPresenter/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'>
              <Setter TargetName='b' Property='Background' Value='#0F171E'/>
            </Trigger>
            <Trigger Property='IsSelected' Value='True'>
              <Setter TargetName='b' Property='Background' Value='#0F2633'/>
              <Setter TargetName='b' Property='BorderBrush' Value='#3EC6FF'/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key='LogLine' TargetType='ListBoxItem'>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ListBoxItem'>
          <Border x:Name='b' Background='Transparent' Padding='6,0'>
            <ContentPresenter/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsSelected' Value='True'>
              <Setter TargetName='b' Property='Background' Value='#123142'/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style TargetType='ListBox'>
    <Setter Property='Background' Value='Transparent'/>
    <Setter Property='BorderThickness' Value='0'/>
    <Setter Property='ScrollViewer.HorizontalScrollBarVisibility' Value='Disabled'/>
  </Style>

  <!-- Thin scroll bars -->
  <Style x:Key='ScrollThumb' TargetType='Thumb'>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='Thumb'>
          <Border x:Name='t' Background='#2A3B48' Margin='2'/>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'>
              <Setter TargetName='t' Property='Background' Value='#3EC6FF'/>
            </Trigger>
            <Trigger Property='IsDragging' Value='True'>
              <Setter TargetName='t' Property='Background' Value='#3EC6FF'/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key='ScrollPage' TargetType='RepeatButton'>
    <Setter Property='Focusable' Value='False'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='RepeatButton'>
          <Border Background='Transparent'/>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style TargetType='ScrollBar'>
    <Setter Property='Background' Value='Transparent'/>
    <Setter Property='Width' Value='10'/>
    <Setter Property='MinWidth' Value='10'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ScrollBar'>
          <Grid Background='{TemplateBinding Background}'>
            <Track x:Name='PART_Track' IsDirectionReversed='True'>
              <Track.DecreaseRepeatButton><RepeatButton Style='{StaticResource ScrollPage}' Command='ScrollBar.PageUpCommand'/></Track.DecreaseRepeatButton>
              <Track.IncreaseRepeatButton><RepeatButton Style='{StaticResource ScrollPage}' Command='ScrollBar.PageDownCommand'/></Track.IncreaseRepeatButton>
              <Track.Thumb><Thumb Style='{StaticResource ScrollThumb}'/></Track.Thumb>
            </Track>
          </Grid>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
    <Style.Triggers>
      <Trigger Property='Orientation' Value='Horizontal'>
        <Setter Property='Width' Value='Auto'/>
        <Setter Property='MinWidth' Value='0'/>
        <Setter Property='Height' Value='10'/>
        <Setter Property='MinHeight' Value='10'/>
        <Setter Property='Template'>
          <Setter.Value>
            <ControlTemplate TargetType='ScrollBar'>
              <Grid Background='{TemplateBinding Background}'>
                <Track x:Name='PART_Track' IsDirectionReversed='False'>
                  <Track.DecreaseRepeatButton><RepeatButton Style='{StaticResource ScrollPage}' Command='ScrollBar.PageLeftCommand'/></Track.DecreaseRepeatButton>
                  <Track.IncreaseRepeatButton><RepeatButton Style='{StaticResource ScrollPage}' Command='ScrollBar.PageRightCommand'/></Track.IncreaseRepeatButton>
                  <Track.Thumb><Thumb Style='{StaticResource ScrollThumb}'/></Track.Thumb>
                </Track>
              </Grid>
            </ControlTemplate>
          </Setter.Value>
        </Setter>
      </Trigger>
    </Style.Triggers>
  </Style>

  <Style TargetType='ToolTip'>
    <Setter Property='Background' Value='#0D1319'/>
    <Setter Property='Foreground' Value='#DCE6EC'/>
    <Setter Property='BorderBrush' Value='#3EC6FF'/>
    <Setter Property='Padding' Value='8,5'/>
    <Setter Property='FontSize' Value='12'/>
  </Style>

  <Style x:Key='HudProgress' TargetType='ProgressBar'>
    <Setter Property='Height' Value='4'/>
    <Setter Property='Background' Value='#16222B'/>
    <Setter Property='Foreground' Value='#3EC6FF'/>
    <Setter Property='BorderThickness' Value='0'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ProgressBar'>
          <Grid x:Name='TemplateRoot'>
            <Border Background='{TemplateBinding Background}'/>
            <Border x:Name='PART_Track'/>
            <Border x:Name='PART_Indicator' Background='{TemplateBinding Foreground}' HorizontalAlignment='Left'/>
          </Grid>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
</ResourceDictionary>";
    }
}
