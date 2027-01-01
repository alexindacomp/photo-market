using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace PhotoMarket.App;

/// <summary>A row of round color buttons.</summary>
public sealed partial class ColorRow : UserControl
{
    private static readonly (string Name, uint Color)[] Palette =
    [
        ("Белый", 0xFFFFFFFF), ("Чёрный", 0xFF000000), ("Красный", 0xFFE5322D), ("Оранжевый", 0xFFFF8A00),
        ("Жёлтый", 0xFFFFD60A), ("Зелёный", 0xFF2EB85C), ("Синий", 0xFF2F7BFF), ("Фиолетовый", 0xFF7C3AED),
    ];

    private readonly List<Button> _buttons = [];

    public ColorRow()
    {
        InitializeComponent();
        foreach (var (name, color) in Palette)
        {
            var button = new Button
            {
                Width = 32,
                Height = 32,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(16),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(2),
                Content = new Border
                {
                    Width = 22,
                    Height = 22,
                    CornerRadius = new CornerRadius(11),
                    Background = ToBrush(color),
                    BorderBrush = ToBrush(0x66808080),
                    BorderThickness = new Thickness(1),
                },
            };
            AutomationProperties.SetName(button, name);
            ToolTipService.SetToolTip(button, name);
            button.Click += (_, _) =>
            {
                Selected = color;
                Changed?.Invoke(color);
            };
            _buttons.Add(button);
            Row.Children.Add(button);
        }
        Selected = Palette[0].Color;
    }

    public event Action<uint>? Changed;

    public uint Selected
    {
        get;
        set
        {
            field = value;
            for (var i = 0; i < _buttons.Count; i++)
                _buttons[i].BorderBrush = ToBrush(Palette[i].Color == value ? 0xFF6C78F7 : 0);
        }
    }

    public static SolidColorBrush ToBrush(uint argb) =>
        new(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
}
