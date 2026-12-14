using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;

namespace SpotSearch
{
    /// <summary>Colours and control styles for the whole app (Windows 11-style dark theme).</summary>
    public static class Theme
    {
        public static readonly Brush WindowBg = Make("#FF1C1C21");
        public static readonly Brush PanelBg = Make("#FF17171B");
        public static readonly Brush CardBg = Make("#FF24242A");
        public static readonly Brush Divider = Make("#FF2E2E36");
        public static readonly Brush Text = Make("#FFF2F2F5");
        public static readonly Brush TextMuted = Make("#FF9A9AA6");
        public static readonly Brush TextFaint = Make("#FF6B6B76");
        public static readonly Brush Accent = Make("#FF4C8DFF");
        public static readonly Brush AccentSoft = Make("#334C8DFF");
        public static readonly Brush Amber = Make("#FFF5C26B");
        public static readonly Brush KeyCap = Make("#FF2C2C33");

        public static readonly FontFamily UiFont = new FontFamily("Segoe UI Variable Text, Segoe UI");
        public static readonly FontFamily IconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

        public static Brush Make(string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }

        public static Style S(string key) { return (Style)Application.Current.Resources[key]; }

        public static void Install()
        {
            if (Application.Current == null || Application.Current.Resources.Contains("Primary")) return;
            var dict = (ResourceDictionary)XamlReader.Parse(Xaml);
            Application.Current.Resources.MergedDictionaries.Add(dict);
        }

        private const string Xaml = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>

  <!-- Buttons: one template, with a soft hover overlay -->
  <ControlTemplate x:Key='BtnTemplate' TargetType='Button'>
    <Grid>
      <Border x:Name='bd' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}'
              BorderThickness='{TemplateBinding BorderThickness}' CornerRadius='{TemplateBinding Tag}'/>
      <Border x:Name='hover' Background='#14FFFFFF' CornerRadius='{TemplateBinding Tag}' Visibility='Hidden'/>
      <ContentPresenter Margin='{TemplateBinding Padding}' HorizontalAlignment='Center' VerticalAlignment='Center'/>
    </Grid>
    <ControlTemplate.Triggers>
      <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='hover' Property='Visibility' Value='Visible'/></Trigger>
      <Trigger Property='IsPressed' Value='True'><Setter TargetName='hover' Property='Background' Value='#22FFFFFF'/></Trigger>
      <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.4'/></Trigger>
    </ControlTemplate.Triggers>
  </ControlTemplate>

  <Style x:Key='Ghost' TargetType='Button'>
    <Setter Property='Template' Value='{StaticResource BtnTemplate}'/>
    <Setter Property='Tag'><Setter.Value><CornerRadius>8</CornerRadius></Setter.Value></Setter>
    <Setter Property='Background' Value='Transparent'/>
    <Setter Property='Foreground' Value='#FFE6E6EB'/>
    <Setter Property='BorderThickness' Value='0'/>
    <Setter Property='Padding' Value='12,7'/>
    <Setter Property='FontSize' Value='12.5'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
  </Style>
  <Style x:Key='Subtle' TargetType='Button' BasedOn='{StaticResource Ghost}'>
    <Setter Property='Background' Value='#FF2C2C33'/>
  </Style>
  <Style x:Key='Primary' TargetType='Button' BasedOn='{StaticResource Ghost}'>
    <Setter Property='Background' Value='#FF4C8DFF'/>
    <Setter Property='Foreground' Value='White'/>
    <Setter Property='FontWeight' Value='SemiBold'/>
  </Style>
  <Style x:Key='Chip' TargetType='Button' BasedOn='{StaticResource Ghost}'>
    <Setter Property='Tag'><Setter.Value><CornerRadius>14</CornerRadius></Setter.Value></Setter>
    <Setter Property='Padding' Value='12,5'/>
    <Setter Property='FontSize' Value='12'/>
    <Setter Property='Foreground' Value='#FF9A9AA6'/>
    <Setter Property='Margin' Value='0,0,6,0'/>
  </Style>
  <Style x:Key='IconButton' TargetType='Button' BasedOn='{StaticResource Ghost}'>
    <Setter Property='FontFamily' Value='Segoe Fluent Icons, Segoe MDL2 Assets'/>
    <Setter Property='FontSize' Value='15'/>
    <Setter Property='Width' Value='34'/>
    <Setter Property='Height' Value='34'/>
    <Setter Property='Padding' Value='0'/>
    <Setter Property='Foreground' Value='#FF9A9AA6'/>
  </Style>

  <!-- Text fields -->
  <Style x:Key='Bare' TargetType='TextBox'>
    <Setter Property='Background' Value='Transparent'/>
    <Setter Property='BorderThickness' Value='0'/>
    <Setter Property='Foreground' Value='#FFF2F2F5'/>
    <Setter Property='CaretBrush' Value='#FF4C8DFF'/>
    <Setter Property='SelectionBrush' Value='#FF4C8DFF'/>
    <Setter Property='SelectionOpacity' Value='0.28'/>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='TextBox'>
          <ScrollViewer x:Name='PART_ContentHost' Focusable='False' VerticalAlignment='Center'
                        HorizontalScrollBarVisibility='Hidden' VerticalScrollBarVisibility='Hidden'/>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key='Field' TargetType='TextBox' BasedOn='{StaticResource Bare}'>
    <Setter Property='FontSize' Value='13'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='TextBox'>
          <Border x:Name='bd' Background='#FF17171B' BorderBrush='#FF34343D' BorderThickness='1' CornerRadius='7' Padding='10,6'>
            <ScrollViewer x:Name='PART_ContentHost' Focusable='False' HorizontalScrollBarVisibility='Hidden' VerticalScrollBarVisibility='Hidden'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='bd' Property='BorderBrush' Value='#FF4C8DFF'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <!-- Toggle switch (CheckBox) -->
  <Style TargetType='CheckBox'>
    <Setter Property='Foreground' Value='#FFF2F2F5'/>
    <Setter Property='Cursor' Value='Hand'/>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='CheckBox'>
          <Grid Background='Transparent'>
            <Grid.ColumnDefinitions><ColumnDefinition Width='*'/><ColumnDefinition Width='Auto'/></Grid.ColumnDefinitions>
            <ContentPresenter VerticalAlignment='Center' Margin='0,0,20,0'/>
            <Border x:Name='track' Grid.Column='1' Width='40' Height='20' CornerRadius='10' Background='#FF3A3A44' VerticalAlignment='Center'>
              <Ellipse x:Name='knob' Width='14' Height='14' Fill='#FFD0D0D8' HorizontalAlignment='Left' Margin='3,0,0,0'/>
            </Border>
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property='IsChecked' Value='True'>
              <Setter TargetName='track' Property='Background' Value='#FF4C8DFF'/>
              <Setter TargetName='knob' Property='HorizontalAlignment' Value='Right'/>
              <Setter TargetName='knob' Property='Margin' Value='0,0,3,0'/>
              <Setter TargetName='knob' Property='Fill' Value='White'/>
            </Trigger>
            <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.45'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <!-- Lists -->
  <Style TargetType='ListBox'>
    <Setter Property='Background' Value='Transparent'/>
    <Setter Property='BorderThickness' Value='0'/>
    <Setter Property='Padding' Value='0'/>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
    <Setter Property='ScrollViewer.HorizontalScrollBarVisibility' Value='Disabled'/>
  </Style>
  <Style TargetType='ListBoxItem'>
    <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
    <Setter Property='HorizontalContentAlignment' Value='Stretch'/>
    <Setter Property='Margin' Value='0,1'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ListBoxItem'>
          <Border x:Name='bd' Background='Transparent' CornerRadius='8'>
            <ContentPresenter/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='bd' Property='Background' Value='#0DFFFFFF'/></Trigger>
            <Trigger Property='IsSelected' Value='True'><Setter TargetName='bd' Property='Background' Value='#334C8DFF'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <!-- Slim scrollbars -->
  <ControlTemplate x:Key='ThumbT' TargetType='Thumb'>
    <Border Background='#33FFFFFF' CornerRadius='3'/>
  </ControlTemplate>
  <Style TargetType='ScrollBar'>
    <Setter Property='Background' Value='Transparent'/>
    <Setter Property='MinWidth' Value='0'/>
    <Setter Property='MinHeight' Value='0'/>
    <Setter Property='Width' Value='6'/>
    <Setter Property='Margin' Value='4,2,0,2'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ScrollBar'>
          <Track x:Name='PART_Track' IsDirectionReversed='True'>
            <Track.Thumb><Thumb Template='{StaticResource ThumbT}'/></Track.Thumb>
          </Track>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
    <Style.Triggers>
      <Trigger Property='Orientation' Value='Horizontal'>
        <Setter Property='Width' Value='Auto'/>
        <Setter Property='Height' Value='6'/>
        <Setter Property='Template'>
          <Setter.Value>
            <ControlTemplate TargetType='ScrollBar'>
              <Track x:Name='PART_Track'>
                <Track.Thumb><Thumb Template='{StaticResource ThumbT}'/></Track.Thumb>
              </Track>
            </ControlTemplate>
          </Setter.Value>
        </Setter>
      </Trigger>
    </Style.Triggers>
  </Style>

  <!-- Menus and tooltips -->
  <Style TargetType='ContextMenu'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ContextMenu'>
          <Border Background='#FF26262D' BorderBrush='#FF3A3A44' BorderThickness='1' CornerRadius='8' Padding='4'>
            <StackPanel IsItemsHost='True'/>
          </Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style TargetType='MenuItem'>
    <Setter Property='Foreground' Value='#FFE6E6EB'/>
    <Setter Property='FontSize' Value='12.5'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='MenuItem'>
          <Border x:Name='bd' Background='Transparent' CornerRadius='5' Padding='12,7' MinWidth='210'>
            <ContentPresenter ContentSource='Header' RecognizesAccessKey='True'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsHighlighted' Value='True'><Setter TargetName='bd' Property='Background' Value='#334C8DFF'/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key='MenuSep' TargetType='Separator'>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='Separator'><Border Height='1' Background='#FF3A3A44' Margin='6,4'/></ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style TargetType='ToolTip'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ToolTip'>
          <Border Background='#FF26262D' BorderBrush='#FF3A3A44' BorderThickness='1' CornerRadius='6' Padding='8,5'>
            <ContentPresenter TextBlock.Foreground='#FFE6E6EB' TextBlock.FontSize='12'/>
          </Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
</ResourceDictionary>";
    }
}
