using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace PhotoMarket.App;

/// <summary>A slider with a name and a visible value. A double click returns the initial value.</summary>
public sealed partial class EditSlider : UserControl
{
    private bool _setting;

    public EditSlider()
    {
        InitializeComponent();
        Track.Minimum = -100;
        Track.Maximum = 100;
        ShowValue();
    }

    /// <summary>The user moved the slider. Does not fire when the value is set from code.</summary>
    public event Action<EditSlider, double>? Changed;

    public string Title
    {
        get => TitleText.Text;
        set
        {
            TitleText.Text = value;
            AutomationProperties.SetName(Track, value);
        }
    }

    public double Minimum { get => Track.Minimum; set { Track.Minimum = value; ShowValue(); } }
    public double Maximum { get => Track.Maximum; set => Track.Maximum = value; }
    public double Initial { get; set { field = value; Value = value; } }

    public double Value
    {
        get => Track.Value;
        set
        {
            _setting = true;
            Track.Value = value;
            _setting = false;
            ShowValue();
        }
    }

    private void ShowValue() => ValueText.Text = Track.Minimum < 0 && Track.Value > 0 ? $"+{Track.Value:0}" : $"{Track.Value:0}";

    private void OnValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        ShowValue();
        if (!_setting)
            Changed?.Invoke(this, Track.Value);
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        Value = Initial;
        Changed?.Invoke(this, Initial);
    }
}
