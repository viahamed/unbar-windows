using System.Windows;
using System.Windows.Media;

namespace UnbarWindows.Dialogs
{
    // Free colour picker for Settings → Colours: HSL
    // sliders, a round swatch and a filled preview whose text turns
    // white or black by itself. Picked is the chosen colour after Apply.
    public partial class ColorPickerDialog : DialogWindow
    {
        private bool _ready;

        public Color Picked { get; private set; }

        public ColorPickerDialog(string title, Color initial)
        {
            InitializeComponent();
            SetTitle(title, TitleText);
            HueLabel.Text = Strings.Get("color_hue");
            SatLabel.Text = Strings.Get("color_saturation");
            LightLabel.Text = Strings.Get("color_lightness");
            System.Windows.Automation.AutomationProperties.SetName(HueSlider, HueLabel.Text);
            System.Windows.Automation.AutomationProperties.SetName(SatSlider, SatLabel.Text);
            System.Windows.Automation.AutomationProperties.SetName(LightSlider, LightLabel.Text);
            CancelButton.Content = Strings.Get("cancel");
            ApplyButton.Content = Strings.Get("colors_apply");
            double h, s, l;
            ColorPalette.ToHsl(initial, out h, out s, out l);
            HueSlider.Value = h;
            SatSlider.Value = s;
            LightSlider.Value = l;
            _ready = true;
            UpdatePreview();
        }

        private Color Current
        {
            get { return ColorPalette.FromHsl(HueSlider.Value, SatSlider.Value, LightSlider.Value); }
        }

        private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_ready) UpdatePreview();
        }

        private void UpdatePreview()
        {
            Color c = Current;
            var fill = new SolidColorBrush(c);
            fill.Freeze();
            PreviewDot.Background = fill;
            PreviewPill.Background = fill;
            var text = new SolidColorBrush(ColorPalette.ReadableOn(c));
            text.Freeze();
            PreviewPillText.Foreground = text;
            HueSlider.Foreground = fill;
            SatSlider.Foreground = fill;
            LightSlider.Foreground = fill;
        }

        private void ApplyButton_Click(object sender, RoutedEventArgs e)
        {
            Picked = Current;
            DialogResult = true;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
