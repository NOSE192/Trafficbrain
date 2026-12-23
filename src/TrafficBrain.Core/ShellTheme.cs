using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace TrafficBrain.Core;

// Design tokens, control styles and small factories of the final shell.
// Rules: bright yellow means "active / selected / primary action". Aircraft
// and route colours belong to the map; the shell only mirrors them.
internal static class ShellTheme
{
    public static readonly SolidColorBrush Chrome = Solid("#1A1F28");
    public static readonly SolidColorBrush Panel = Solid("#212734");
    public static readonly SolidColorBrush Raised = Solid("#2A3241");
    public static readonly SolidColorBrush Hover = Solid("#354052");
    public static readonly SolidColorBrush Line = Solid("#343D4D");
    public static readonly SolidColorBrush Ink = Solid("#E9ECF2");
    public static readonly SolidColorBrush Ink2 = Solid("#A6B0C2");
    public static readonly SolidColorBrush Ink3 = Solid("#77829A");
    public static readonly SolidColorBrush Active = Solid("#FFC72C");
    public static readonly SolidColorBrush ActiveInk = Solid("#1C1704");
    public static readonly SolidColorBrush Ok = Solid("#46C98B");
    public static readonly SolidColorBrush Warn = Solid("#FF9F43");
    public static readonly SolidColorBrush Danger = Solid("#FF6B6B");

    // Bahnschrift (DIN, the airport signage face) ships with Windows 10+.
    public static readonly FontFamily Display = new("Bahnschrift, Segoe UI");
    public static readonly FontFamily Mono = new("Cascadia Mono, Consolas");

    private static ResourceDictionary? _resources;
    public static ResourceDictionary Resources => _resources ??= Build();

    private static SolidColorBrush Solid(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    // ------------------------------------------------------------ factories

    public static TextBlock Label(string text, double size = 13,
        Brush? color = null, bool bold = false, FontFamily? font = null)
    {
        var block = new TextBlock
        {
            Text = text, FontSize = size,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (color != null) block.Foreground = color;
        if (bold) block.FontWeight = FontWeights.SemiBold;
        if (font != null) block.FontFamily = font;
        return block;
    }

    // 24x24 stroke icon (see ShellIcons). Without a brush it follows the
    // foreground of whatever contains it, so button states just work.
    public static Viewbox Icon(string data, double size = 18,
        Brush? brush = null, bool filled = false)
    {
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(data),
            StrokeThickness = filled ? 0 : 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        var paint = filled ? Shape.FillProperty : Shape.StrokeProperty;
        if (brush != null) path.SetValue(paint, brush);
        else path.SetBinding(paint, new Binding
        {
            Path = new PropertyPath(TextElement.ForegroundProperty),
            RelativeSource = RelativeSource.Self
        });
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(path);
        return new Viewbox { Width = size, Height = size, Child = canvas };
    }

    public static Button NewButton(string style, object content,
        string automationId, string? tip = null)
    {
        var button = new Button
        {
            Content = content, ToolTip = tip,
            Style = (Style)Resources[style]
        };
        AutomationProperties.SetAutomationId(button, automationId);
        if (tip != null) AutomationProperties.SetName(button, tip);
        return button;
    }

    public static StackPanel IconLabel(string icon, string label)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(Icon(icon, 16));
        var text = Label(label, 12.5);
        text.Margin = new Thickness(7, 0, 0, 0);
        panel.Children.Add(text);
        return panel;
    }

    // Card floating over the map. The shadow sits on its own layer: an
    // Effect on the content itself would blur all its text.
    public static Grid Floating(UIElement child, Thickness padding)
    {
        var host = new Grid();
        host.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8), Background = Panel,
            Effect = new DropShadowEffect
            {
                BlurRadius = 24, ShadowDepth = 6, Direction = 270,
                Opacity = 0.45, Color = Colors.Black
            }
        });
        host.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8), Background = Panel,
            BorderBrush = Line, BorderThickness = new Thickness(1),
            Padding = padding, Child = child
        });
        return host;
    }

    public static StackPanel EmptyState(string icon, string title,
        string body, UIElement? action = null)
    {
        var stack = new StackPanel
        {
            Margin = new Thickness(28, 48, 28, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        var glyph = Icon(icon, 30, Ink3);
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(glyph);
        var heading = Label(title, 14, bold: true);
        heading.HorizontalAlignment = HorizontalAlignment.Center;
        heading.Margin = new Thickness(0, 14, 0, 6);
        stack.Children.Add(heading);
        var text = Label(body, 12.5, Ink2);
        text.TextWrapping = TextWrapping.Wrap;
        text.TextAlignment = TextAlignment.Center;
        stack.Children.Add(text);
        if (action is FrameworkElement element)
        {
            element.HorizontalAlignment = HorizontalAlignment.Center;
            element.Margin = new Thickness(0, 16, 0, 0);
            stack.Children.Add(element);
        }
        return stack;
    }

    // Program.cs styles every TextBlock on the window. Inside the shell
    // text must inherit from its container (button states need it).
    public static T Isolate<T>(T element) where T : FrameworkElement
    {
        element.Resources[typeof(TextBlock)] = new Style(typeof(TextBlock));
        return element;
    }

    // --------------------------------------------------------- window chrome

    public static void ApplyWindowChrome(Window window)
    {
        window.Icon = AppIcon();
        void Paint()
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            var on = 1;                                   // dark title bar
            if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0)
                _ = DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int));
            var caption = 0x00281F1A;                     // Chrome, as BGR
            _ = DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
        }
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) Paint();
        else window.SourceInitialized += (_, _) => Paint();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd, int attribute, ref int value, int size);

    private static ImageSource AppIcon()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRoundedRectangle(Active, null, new Rect(2, 2, 60, 60), 14, 14);
            dc.PushTransform(new TranslateTransform(11, 11));
            dc.PushTransform(new ScaleTransform(1.75, 1.75));
            dc.DrawGeometry(ActiveInk, null, Geometry.Parse(ShellIcons.PlaneSolid));
            dc.Pop();
            dc.Pop();
        }
        var bitmap = new RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    // ---------------------------------------------------------------- styles

    private static ResourceDictionary Build()
    {
        var resources = (ResourceDictionary)XamlReader.Parse(Xaml);
        resources["S.Chrome"] = Chrome;
        resources["S.Panel"] = Panel;
        resources["S.Raised"] = Raised;
        resources["S.Hover"] = Hover;
        resources["S.Line"] = Line;
        resources["S.Ink"] = Ink;
        resources["S.Ink2"] = Ink2;
        resources["S.Ink3"] = Ink3;
        resources["S.Active"] = Active;
        resources["S.ActiveInk"] = ActiveInk;
        resources["S.Danger"] = Danger;
        return resources;
    }

    private const string Xaml = """
<ResourceDictionary
    xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">

  <Style x:Key="S.Focus">
    <Setter Property="Control.Template">
      <Setter.Value>
        <ControlTemplate>
          <Rectangle Margin="-2" RadiusX="7" RadiusY="7" StrokeThickness="1.5"
                     Stroke="{DynamicResource S.Active}"/>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <ControlTemplate x:Key="S.ButtonTemplate" TargetType="Button">
    <Border Background="{TemplateBinding Background}"
            BorderBrush="{TemplateBinding BorderBrush}"
            BorderThickness="{TemplateBinding BorderThickness}"
            CornerRadius="6" SnapsToDevicePixels="True">
      <ContentPresenter Margin="{TemplateBinding Padding}"
          HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}"
          VerticalAlignment="{TemplateBinding VerticalContentAlignment}"/>
    </Border>
  </ControlTemplate>

  <Style x:Key="S.Button" TargetType="Button">
    <Setter Property="Template" Value="{StaticResource S.ButtonTemplate}"/>
    <Setter Property="Background" Value="{DynamicResource S.Raised}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource S.Line}"/>
    <Setter Property="BorderThickness" Value="1"/>
    <Setter Property="Foreground" Value="{DynamicResource S.Ink}"/>
    <Setter Property="Height" Value="32"/>
    <Setter Property="Padding" Value="12,0"/>
    <Setter Property="FontSize" Value="12.5"/>
    <Setter Property="FontWeight" Value="SemiBold"/>
    <Setter Property="HorizontalContentAlignment" Value="Center"/>
    <Setter Property="VerticalContentAlignment" Value="Center"/>
    <Setter Property="Cursor" Value="Hand"/>
    <Setter Property="FocusVisualStyle" Value="{StaticResource S.Focus}"/>
    <Style.Triggers>
      <Trigger Property="IsMouseOver" Value="True">
        <Setter Property="Background" Value="{DynamicResource S.Hover}"/>
      </Trigger>
      <Trigger Property="Tag" Value="on">
        <Setter Property="Background" Value="{DynamicResource S.Active}"/>
        <Setter Property="BorderBrush" Value="{DynamicResource S.Active}"/>
        <Setter Property="Foreground" Value="{DynamicResource S.ActiveInk}"/>
      </Trigger>
      <Trigger Property="IsPressed" Value="True">
        <Setter Property="Opacity" Value="0.8"/>
      </Trigger>
      <Trigger Property="IsEnabled" Value="False">
        <Setter Property="Opacity" Value="0.38"/>
      </Trigger>
    </Style.Triggers>
  </Style>

  <Style x:Key="S.Button.Primary" TargetType="Button" BasedOn="{StaticResource S.Button}">
    <Setter Property="Background" Value="{DynamicResource S.Active}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource S.Active}"/>
    <Setter Property="Foreground" Value="{DynamicResource S.ActiveInk}"/>
    <Style.Triggers>
      <Trigger Property="IsMouseOver" Value="True">
        <Setter Property="Background" Value="#FFD55F"/>
      </Trigger>
      <Trigger Property="IsEnabled" Value="False">
        <Setter Property="Background" Value="{DynamicResource S.Raised}"/>
        <Setter Property="BorderBrush" Value="{DynamicResource S.Line}"/>
        <Setter Property="Foreground" Value="{DynamicResource S.Ink3}"/>
        <Setter Property="Opacity" Value="1"/>
      </Trigger>
    </Style.Triggers>
  </Style>

  <Style x:Key="S.Button.Danger" TargetType="Button" BasedOn="{StaticResource S.Button}">
    <Setter Property="Background" Value="{DynamicResource S.Danger}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource S.Danger}"/>
    <Setter Property="Foreground" Value="#2B0606"/>
    <Style.Triggers>
      <Trigger Property="IsMouseOver" Value="True">
        <Setter Property="Background" Value="#FF8A8A"/>
      </Trigger>
    </Style.Triggers>
  </Style>

  <!-- Neutral until hovered: destructive actions should not shout. -->
  <Style x:Key="S.Button.Destructive" TargetType="Button" BasedOn="{StaticResource S.Button}">
    <Style.Triggers>
      <Trigger Property="IsMouseOver" Value="True">
        <Setter Property="Background" Value="#3A2730"/>
        <Setter Property="BorderBrush" Value="{DynamicResource S.Danger}"/>
        <Setter Property="Foreground" Value="{DynamicResource S.Danger}"/>
      </Trigger>
    </Style.Triggers>
  </Style>

  <Style x:Key="S.Button.Ghost" TargetType="Button" BasedOn="{StaticResource S.Button}">
    <Setter Property="Background" Value="Transparent"/>
    <Setter Property="BorderBrush" Value="Transparent"/>
    <Style.Triggers>
      <Trigger Property="IsMouseOver" Value="True">
        <Setter Property="Background" Value="{DynamicResource S.Raised}"/>
      </Trigger>
      <Trigger Property="Tag" Value="on">
        <Setter Property="Background" Value="{DynamicResource S.Active}"/>
        <Setter Property="Foreground" Value="{DynamicResource S.ActiveInk}"/>
      </Trigger>
    </Style.Triggers>
  </Style>

  <Style x:Key="S.Rail" TargetType="Button" BasedOn="{StaticResource S.Button.Ghost}">
    <Setter Property="Width" Value="64"/>
    <Setter Property="Height" Value="56"/>
    <Setter Property="Padding" Value="0"/>
    <Setter Property="Margin" Value="0,0,0,4"/>
    <Setter Property="Foreground" Value="{DynamicResource S.Ink2}"/>
    <Setter Property="FontWeight" Value="Normal"/>
    <Setter Property="HorizontalContentAlignment" Value="Stretch"/>
    <Setter Property="VerticalContentAlignment" Value="Stretch"/>
    <Style.Triggers>
      <Trigger Property="IsMouseOver" Value="True">
        <Setter Property="Foreground" Value="{DynamicResource S.Ink}"/>
      </Trigger>
      <Trigger Property="Tag" Value="on">
        <Setter Property="Background" Value="{DynamicResource S.Active}"/>
        <Setter Property="Foreground" Value="{DynamicResource S.ActiveInk}"/>
      </Trigger>
    </Style.Triggers>
  </Style>

  <Style x:Key="S.Tool" TargetType="Button" BasedOn="{StaticResource S.Button.Ghost}">
    <Setter Property="Width" Value="34"/>
    <Setter Property="Height" Value="34"/>
    <Setter Property="Padding" Value="0"/>
  </Style>

  <ControlTemplate x:Key="S.StripTemplate" TargetType="Button">
    <Border Background="{TemplateBinding Background}"
            BorderBrush="{TemplateBinding BorderBrush}"
            BorderThickness="1" CornerRadius="4">
      <ContentPresenter HorizontalAlignment="Stretch"/>
    </Border>
  </ControlTemplate>

  <Style x:Key="S.Strip" TargetType="Button">
    <Setter Property="Template" Value="{StaticResource S.StripTemplate}"/>
    <Setter Property="Background" Value="{DynamicResource S.Raised}"/>
    <Setter Property="BorderBrush" Value="Transparent"/>
    <Setter Property="Foreground" Value="{DynamicResource S.Ink}"/>
    <Setter Property="Cursor" Value="Hand"/>
    <Setter Property="FocusVisualStyle" Value="{StaticResource S.Focus}"/>
    <Style.Triggers>
      <Trigger Property="IsMouseOver" Value="True">
        <Setter Property="Background" Value="{DynamicResource S.Hover}"/>
      </Trigger>
      <Trigger Property="Tag" Value="on">
        <Setter Property="Background" Value="#2D413F"/>
        <Setter Property="BorderBrush" Value="#5A32CD32"/>
      </Trigger>
    </Style.Triggers>
  </Style>

  <Style x:Key="S.Switch" TargetType="CheckBox">
    <Setter Property="Foreground" Value="{DynamicResource S.Ink}"/>
    <Setter Property="Cursor" Value="Hand"/>
    <Setter Property="FocusVisualStyle" Value="{StaticResource S.Focus}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="CheckBox">
          <DockPanel Background="Transparent">
            <Border x:Name="track" DockPanel.Dock="Right" Width="34" Height="18"
                    CornerRadius="9" Background="#465166" Margin="10,0,0,0">
              <Ellipse x:Name="thumb" Width="12" Height="12" Margin="3,0"
                       Fill="#E9ECF2" HorizontalAlignment="Left"/>
            </Border>
            <ContentPresenter VerticalAlignment="Center"/>
          </DockPanel>
          <ControlTemplate.Triggers>
            <Trigger Property="IsChecked" Value="True">
              <Setter TargetName="track" Property="Background" Value="{DynamicResource S.Active}"/>
              <Setter TargetName="thumb" Property="HorizontalAlignment" Value="Right"/>
              <Setter TargetName="thumb" Property="Fill" Value="{DynamicResource S.ActiveInk}"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="S.TextBox" TargetType="TextBox">
    <Setter Property="Background" Value="{DynamicResource S.Chrome}"/>
    <Setter Property="Foreground" Value="{DynamicResource S.Ink}"/>
    <Setter Property="CaretBrush" Value="{DynamicResource S.Ink}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource S.Line}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="TextBox">
          <Border x:Name="box" Background="{TemplateBinding Background}"
                  BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="1" CornerRadius="6">
            <ScrollViewer x:Name="PART_ContentHost" VerticalAlignment="Center"
                          Margin="{TemplateBinding Padding}"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsKeyboardFocused" Value="True">
              <Setter TargetName="box" Property="BorderBrush" Value="{DynamicResource S.Active}"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <!-- Time in its own column so wrapped lines and stack traces line up. -->
  <DataTemplate x:Key="S.LogRow">
    <DockPanel>
      <TextBlock DockPanel.Dock="Left" Width="68" Text="{Binding Time, Mode=OneWay}"
                 Foreground="{DynamicResource S.Ink3}"/>
      <TextBlock Text="{Binding Message, Mode=OneWay}" Foreground="{Binding Colour, Mode=OneWay}"
                 TextWrapping="Wrap"/>
    </DockPanel>
  </DataTemplate>

  <Style x:Key="S.LogList" TargetType="ListBox">
    <Setter Property="Background" Value="Transparent"/>
    <Setter Property="BorderThickness" Value="0"/>
    <Setter Property="Foreground" Value="{DynamicResource S.Ink}"/>
    <Setter Property="ScrollViewer.HorizontalScrollBarVisibility" Value="Disabled"/>
    <Setter Property="ItemContainerStyle">
      <Setter.Value>
        <Style TargetType="ListBoxItem">
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="ListBoxItem">
                <Border x:Name="row" Padding="8,1.5" Background="Transparent">
                  <ContentPresenter/>
                </Border>
                <ControlTemplate.Triggers>
                  <Trigger Property="IsMouseOver" Value="True">
                    <Setter TargetName="row" Property="Background" Value="#12FFFFFF"/>
                  </Trigger>
                  <Trigger Property="IsSelected" Value="True">
                    <Setter TargetName="row" Property="Background" Value="#33FFC72C"/>
                  </Trigger>
                </ControlTemplate.Triggers>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
        </Style>
      </Setter.Value>
    </Setter>
  </Style>

  <Style TargetType="ToolTip">
    <Setter Property="Background" Value="#0F131A"/>
    <Setter Property="Foreground" Value="{DynamicResource S.Ink}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource S.Line}"/>
    <Setter Property="Padding" Value="10,6"/>
    <Setter Property="FontSize" Value="12"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="ToolTip">
          <Border Background="{TemplateBinding Background}"
                  BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="1" CornerRadius="6"
                  Padding="{TemplateBinding Padding}">
            <ContentPresenter/>
          </Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="S.Thumb" TargetType="Thumb">
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Thumb">
          <Border Margin="2" CornerRadius="3" Background="#4C576B"/>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style TargetType="ScrollBar">
    <Setter Property="Background" Value="Transparent"/>
    <Setter Property="Width" Value="10"/>
    <Setter Property="MinWidth" Value="10"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="ScrollBar">
          <Grid Background="{TemplateBinding Background}">
            <Track x:Name="PART_Track" IsDirectionReversed="True">
              <Track.DecreaseRepeatButton>
                <RepeatButton Command="ScrollBar.PageUpCommand" Opacity="0" Focusable="False"/>
              </Track.DecreaseRepeatButton>
              <Track.Thumb><Thumb Style="{StaticResource S.Thumb}"/></Track.Thumb>
              <Track.IncreaseRepeatButton>
                <RepeatButton Command="ScrollBar.PageDownCommand" Opacity="0" Focusable="False"/>
              </Track.IncreaseRepeatButton>
            </Track>
          </Grid>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
    <Style.Triggers>
      <Trigger Property="Orientation" Value="Horizontal">
        <Setter Property="Width" Value="Auto"/>
        <Setter Property="MinWidth" Value="0"/>
        <Setter Property="Height" Value="10"/>
        <Setter Property="Template">
          <Setter.Value>
            <ControlTemplate TargetType="ScrollBar">
              <Grid Background="{TemplateBinding Background}">
                <Track x:Name="PART_Track">
                  <Track.DecreaseRepeatButton>
                    <RepeatButton Command="ScrollBar.PageLeftCommand" Opacity="0" Focusable="False"/>
                  </Track.DecreaseRepeatButton>
                  <Track.Thumb><Thumb Style="{StaticResource S.Thumb}"/></Track.Thumb>
                  <Track.IncreaseRepeatButton>
                    <RepeatButton Command="ScrollBar.PageRightCommand" Opacity="0" Focusable="False"/>
                  </Track.IncreaseRepeatButton>
                </Track>
              </Grid>
            </ControlTemplate>
          </Setter.Value>
        </Setter>
      </Trigger>
    </Style.Triggers>
  </Style>
</ResourceDictionary>
""";
}

// 24x24 icon paths, from Lucide (ISC licence, https://lucide.dev).
internal static class ShellIcons
{
    public const string PlaneSolid =
        "M21 16v-2l-8-5V3.5a1.5 1.5 0 0 0-3 0V9l-8 5v2l8-2.5V19l-2 1.5V22l3.5-1 3.5 1v-1.5L13 19v-5.5z";
    public const string Plane =
        "M17.8 19.2 16 11l3.5-3.5C21 6 21.5 4 21 3c-1-.5-3 0-4.5 1.5L13 8 4.8 6.2c-.5-.1-.9.1-1.1.5l-.3.5c-.2.5-.1 1 .3 1.3L9 12l-2 3H4l-1 1 3 2 2 3 1-1v-3l3-2 3.5 5.3c.3.4.8.5 1.3.3l.5-.2c.4-.3.6-.7.5-1.2";
    public const string Tower =
        "M18.2 12.27 20 6H4l1.8 6.27a1 1 0 0 0 .95.73h10.5a1 1 0 0 0 .96-.73Z M8 13v9 M16 22v-9 M9 6l1 7 M15 6l-1 7 M12 6V2 M13 2h-2";
    public const string Log =
        "M15 12h-5 M15 8h-5 M19 17V5a2 2 0 0 0-2-2H4 M8 21h12a2 2 0 0 0 2-2v-1a1 1 0 0 0-1-1H11a1 1 0 0 0-1 1v1a2 2 0 1 1-4 0V5a2 2 0 1 0-4 0v2a1 1 0 0 0 1 1h3";
    public const string Sliders =
        "M10 5H3 M12 19H3 M14 3v4 M16 17v4 M21 12h-9 M21 19h-5 M21 5h-7 M8 10v4 M8 12H3";
    public const string Plus = "M5 12h14 M12 5v14";
    public const string Minus = "M5 12h14";
    public const string Follow =
        "M5.43 20.9a1 1 0 0 1-1.36-1.28l7-17a1 1 0 0 1 1.85 0l7 17a1 1 0 0 1-1.35 1.28l-5.28-2.5a3 3 0 0 0-2.58 0z";
    public const string Locate =
        "M2 12h3 M19 12h3 M12 2v3 M12 19v3 M5 12a7 7 0 1 0 14 0a7 7 0 1 0-14 0 M9 12a3 3 0 1 0 6 0a3 3 0 1 0-6 0";
    public const string Frame =
        "M3 7V5a2 2 0 0 1 2-2h2 M17 3h2a2 2 0 0 1 2 2v2 M21 17v2a2 2 0 0 1-2 2h-2 M7 21H5a2 2 0 0 1-2-2v-2";
    public const string Moon = "M12 3a6 6 0 0 0 9 9 9 9 0 1 1-9-9Z";
    public const string Legend =
        "M9 6h12 M9 12h12 M9 18h12 M4 6h.01 M4 12h.01 M4 18h.01";
    public const string Grid =
        "M4 4h16v16H4z M4 9.3h16 M4 14.7h16 M9.3 4v16 M14.7 4v16";
    public const string Pause = "M7 4h2v16H7z M15 4h2v16h-2z";
    public const string Play =
        "M6 5a1 1 0 0 1 1.5-.86l11 7a1 1 0 0 1 0 1.72l-11 7A1 1 0 0 1 6 19z";
    public const string Trash =
        "M10 11v6 M14 11v6 M19 6v14a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6 M3 6h18 M8 6V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2";
    public const string Close = "M18 6 6 18 M6 6l12 12";
    public const string Folder =
        "M6 14l1.5-2.9A2 2 0 0 1 9.24 10H20a2 2 0 0 1 1.94 2.5l-1.54 6a2 2 0 0 1-1.95 1.5H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h3.9a2 2 0 0 1 1.69.9l.81 1.2a2 2 0 0 0 1.67.9H18a2 2 0 0 1 2 2v2";
    public const string Copy =
        "M10 8h10a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H10a2 2 0 0 1-2-2V10a2 2 0 0 1 2-2z M4 16c-1.1 0-2-.9-2-2V4c0-1.1.9-2 2-2h10c1.1 0 2 .9 2 2";
    public const string ChevronDown = "M6 9l6 6 6-6";
    public const string North = "M12 3l6 16-6-4-6 4z";
    public const string Radar =
        "M12 12h.01 M5.6 5.6a9 9 0 1 0 12.8 0 M8.5 8.5a5 5 0 1 0 7 0 M12 12 19 5";
    public const string Clock =
        "M12 21a9 9 0 1 0 0-18a9 9 0 1 0 0 18 M12 7v5l3 2";
    public const string Route =
        "M6 19a3 3 0 1 0 0-6 3 3 0 0 0 0 6z M18 11a3 3 0 1 0 0-6 3 3 0 0 0 0 6z M6 16v-3a3 3 0 0 1 3-3h6a3 3 0 0 0 3-3";
}
