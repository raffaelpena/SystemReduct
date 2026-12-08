using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;

namespace SystemReduct.UI
{
    /// <summary>
    /// Paleta Dark Fluent e fabrica de componentes visuais modernos em WPF puro.
    /// </summary>
    public static class Theme
    {
        public static readonly SolidColorBrush BgWindow = BrushFromHex("#0D1117");
        public static readonly SolidColorBrush BgSidebar = BrushFromHex("#121822");
        public static readonly SolidColorBrush BgCard = BrushFromHex("#161E2B");
        public static readonly SolidColorBrush BgCardHover = BrushFromHex("#1D2738");
        public static readonly SolidColorBrush BgInput = BrushFromHex("#0F1520");
        public static readonly SolidColorBrush BorderSubtle = BrushFromHex("#253045");
        public static readonly SolidColorBrush BorderStrong = BrushFromHex("#334155");

        public static readonly SolidColorBrush TextPrimary = BrushFromHex("#F1F5F9");
        public static readonly SolidColorBrush TextSecondary = BrushFromHex("#94A3B8");
        public static readonly SolidColorBrush TextMuted = BrushFromHex("#64748B");

        public static readonly SolidColorBrush AccentCpu = BrushFromHex("#38BDF8");    // Cyan
        public static readonly SolidColorBrush AccentRam = BrushFromHex("#A78BFA");    // Violet
        public static readonly SolidColorBrush AccentDisk = BrushFromHex("#F59E0B");   // Amber
        public static readonly SolidColorBrush AccentGpu = BrushFromHex("#34D399");    // Emerald
        public static readonly SolidColorBrush AccentNet = BrushFromHex("#FB7185");    // Rose
        public static readonly SolidColorBrush AccentPrimary = BrushFromHex("#3B82F6");// Blue
        public static readonly SolidColorBrush AccentDanger = BrushFromHex("#EF4444"); // Red
        public static readonly SolidColorBrush AccentSuccess = BrushFromHex("#22C55E");// Green

        public static readonly FontFamily FontUi = new FontFamily("Segoe UI");
        public static readonly FontFamily FontMono = new FontFamily("Consolas");

        public static SolidColorBrush BrushFromHex(string hex)
        {
            Color c = (Color)ColorConverter.ConvertFromString(hex);
            SolidColorBrush b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        public static Color ColorFromHex(string hex)
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }

        public static Border CreateCard(UIElement child, Thickness padding)
        {
            Border b = new Border();
            b.Background = BgCard;
            b.BorderBrush = BorderSubtle;
            b.BorderThickness = new Thickness(1);
            b.CornerRadius = new CornerRadius(10);
            b.Padding = padding;
            b.Child = child;
            return b;
        }

        public static Border CreateCard(UIElement child)
        {
            return CreateCard(child, new Thickness(16));
        }

        public static TextBlock CreateHeading(string text, double size)
        {
            TextBlock tb = new TextBlock();
            tb.Text = text;
            tb.FontFamily = FontUi;
            tb.FontSize = size;
            tb.FontWeight = FontWeights.SemiBold;
            tb.Foreground = TextPrimary;
            return tb;
        }

        public static TextBlock CreateSubtext(string text, double size)
        {
            TextBlock tb = new TextBlock();
            tb.Text = text;
            tb.FontFamily = FontUi;
            tb.FontSize = size;
            tb.Foreground = TextSecondary;
            tb.TextWrapping = TextWrapping.Wrap;
            return tb;
        }

        public static Button CreateAccentButton(string text, SolidColorBrush bg, RoutedEventHandler onClick)
        {
            Button btn = new Button();
            btn.Content = text;
            btn.Background = bg;
            btn.Foreground = Brushes.White;
            btn.FontFamily = FontUi;
            btn.FontSize = 13;
            btn.FontWeight = FontWeights.SemiBold;
            btn.Padding = new Thickness(16, 9, 16, 9);
            btn.Cursor = System.Windows.Input.Cursors.Hand;
            btn.BorderThickness = new Thickness(0);
            btn.Template = CreateRoundedButtonTemplate(6);
            if (onClick != null) btn.Click += onClick;
            return btn;
        }

        public static Button CreateGhostButton(string text, RoutedEventHandler onClick)
        {
            Button btn = new Button();
            btn.Content = text;
            btn.Background = BgCardHover;
            btn.Foreground = TextPrimary;
            btn.BorderBrush = BorderStrong;
            btn.BorderThickness = new Thickness(1);
            btn.FontFamily = FontUi;
            btn.FontSize = 12.5;
            btn.FontWeight = FontWeights.Medium;
            btn.Padding = new Thickness(12, 7, 12, 7);
            btn.Cursor = System.Windows.Input.Cursors.Hand;
            btn.Template = CreateRoundedButtonTemplate(6);
            if (onClick != null) btn.Click += onClick;
            return btn;
        }

        public static ControlTemplate CreateRoundedButtonTemplate(double radius)
        {
            string xaml =
                "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' " +
                "xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>" +
                "  <Border x:Name='bd' Background='{TemplateBinding Background}' " +
                "          BorderBrush='{TemplateBinding BorderBrush}' " +
                "          BorderThickness='{TemplateBinding BorderThickness}' " +
                "          CornerRadius='" + radius + "' Padding='{TemplateBinding Padding}'>" +
                "    <ContentPresenter HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}' " +
                "                      VerticalAlignment='{TemplateBinding VerticalContentAlignment}'/>" +
                "  </Border>" +
                "  <ControlTemplate.Triggers>" +
                "    <Trigger Property='IsMouseOver' Value='True'>" +
                "      <Setter TargetName='bd' Property='Opacity' Value='0.88'/>" +
                "    </Trigger>" +
                "    <Trigger Property='IsPressed' Value='True'>" +
                "      <Setter TargetName='bd' Property='Opacity' Value='0.74'/>" +
                "    </Trigger>" +
                "    <Trigger Property='IsEnabled' Value='False'>" +
                "      <Setter TargetName='bd' Property='Opacity' Value='0.45'/>" +
                "    </Trigger>" +
                "  </ControlTemplate.Triggers>" +
                "</ControlTemplate>";
            return (ControlTemplate)XamlReader.Parse(xaml);
        }

        public static void ApplyDarkDataGridStyle(DataGrid grid)
        {
            grid.Background = BgInput;
            grid.Foreground = TextPrimary;
            grid.BorderBrush = BorderSubtle;
            grid.BorderThickness = new Thickness(1);
            grid.RowBackground = BgInput;
            grid.AlternatingRowBackground = BrushFromHex("#131B28");
            grid.HorizontalGridLinesBrush = BrushFromHex("#1E293B");
            grid.VerticalGridLinesBrush = Brushes.Transparent;
            grid.GridLinesVisibility = DataGridGridLinesVisibility.Horizontal;
            grid.HeadersVisibility = DataGridHeadersVisibility.Column;
            grid.AutoGenerateColumns = false;
            grid.IsReadOnly = true;
            grid.CanUserAddRows = false;
            grid.CanUserDeleteRows = false;
            grid.CanUserResizeRows = false;
            grid.SelectionMode = DataGridSelectionMode.Single;
            grid.SelectionUnit = DataGridSelectionUnit.FullRow;
            grid.RowHeight = 32;
            grid.FontFamily = FontUi;
            grid.FontSize = 12.5;

            string headerStyleXaml =
                "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='DataGridColumnHeader'>" +
                "  <Setter Property='Background' Value='#182233'/>" +
                "  <Setter Property='Foreground' Value='#94A3B8'/>" +
                "  <Setter Property='FontWeight' Value='SemiBold'/>" +
                "  <Setter Property='FontSize' Value='12'/>" +
                "  <Setter Property='Padding' Value='10,8'/>" +
                "  <Setter Property='BorderBrush' Value='#253045'/>" +
                "  <Setter Property='BorderThickness' Value='0,0,0,1'/>" +
                "</Style>";
            grid.ColumnHeaderStyle = (Style)XamlReader.Parse(headerStyleXaml);

            string cellStyleXaml =
                "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='DataGridCell'>" +
                "  <Setter Property='Padding' Value='10,4'/>" +
                "  <Setter Property='BorderThickness' Value='0'/>" +
                "  <Setter Property='FocusVisualStyle' Value='{x:Null}' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'/>" +
                "  <Setter Property='Template'>" +
                "    <Setter.Value>" +
                "      <ControlTemplate TargetType='DataGridCell'>" +
                "        <Border Padding='{TemplateBinding Padding}' Background='{TemplateBinding Background}'>" +
                "          <ContentPresenter VerticalAlignment='Center'/>" +
                "        </Border>" +
                "      </ControlTemplate>" +
                "    </Setter.Value>" +
                "  </Setter>" +
                "  <Style.Triggers>" +
                "    <Trigger Property='IsSelected' Value='True'>" +
                "      <Setter Property='Background' Value='#1E3A5F'/>" +
                "      <Setter Property='Foreground' Value='#FFFFFF'/>" +
                "    </Trigger>" +
                "  </Style.Triggers>" +
                "</Style>";
            grid.CellStyle = (Style)XamlReader.Parse(cellStyleXaml);
        }

        public static CheckBox CreateStyledCheckBox(string label, string tooltip, bool isChecked)
        {
            CheckBox cb = new CheckBox();
            cb.Content = label;
            cb.IsChecked = isChecked;
            cb.Foreground = TextPrimary;
            cb.FontFamily = FontUi;
            cb.FontSize = 13;
            cb.Margin = new Thickness(0, 5, 0, 5);
            if (!string.IsNullOrEmpty(tooltip)) cb.ToolTip = tooltip;
            return cb;
        }
    }
}
