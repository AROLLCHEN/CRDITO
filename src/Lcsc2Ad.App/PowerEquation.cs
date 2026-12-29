using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Lcsc2Ad.App;

// Typeset the limited notation emitted by PowerStage.Step; no expression evaluation.
public sealed class PowerEquation : Decorator
{
    public static readonly DependencyProperty ExpressionProperty = DependencyProperty.Register(
        nameof(Expression), typeof(string), typeof(PowerEquation),
        new PropertyMetadata("", (d,e) => ((PowerEquation)d).Child = Layout((string?)e.NewValue ?? "")));

    public string Expression
    {
        get => (string)GetValue(ExpressionProperty);
        set => SetValue(ExpressionProperty, value);
    }

    private static FrameworkElement Row(params FrameworkElement[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var item in items)
        {
            item.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(item);
        }
        return row;
    }

    private static TextBlock MathText(string text)
    {
        var block = new TextBlock { FontFamily = new FontFamily("Cambria Math, Cambria"), FontSize = 19 };
        text = text.Replace("ᵢₙ", "_in").Replace("ₒ", "_o").Replace("ᵢ", "_i").Replace("ᵥ", "_v");
        foreach (Match token in Regex.Matches(text, @"_[a-zA-Z]+|µ[CFS]|(?<= )V$|[²⁶]|[A-Za-z]|[^A-Za-z_µ²⁶]+"))
        {
            var s = token.Value;
            if (s.StartsWith('_'))
                block.Inlines.Add(new Run(s[1..]) { FontSize = 13, BaselineAlignment = BaselineAlignment.Subscript });
            else if (s is "²" or "⁶")
                block.Inlines.Add(new Run(s == "²" ? " 2" : "6") { FontSize = 13, BaselineAlignment = BaselineAlignment.Superscript });
            else
                block.Inlines.Add(new Run(s) { FontStyle = s.Length == 1 && char.IsAsciiLetter(s[0]) &&
                    !(s == "V" && text.EndsWith(" V")) && s != "E" ? FontStyles.Italic : FontStyles.Normal });
        }
        return block;
    }

    private static FrameworkElement Layout(string text)
    {
        if (text.StartsWith("√(") && text.EndsWith(')'))
        {
            var radicand = new Border { BorderThickness = new Thickness(0,1,0,0),
                Margin = new Thickness(-2,0,0,0), Padding = new Thickness(5,4,3,0), Child = Layout(text[2..^1]) };
            radicand.SetResourceReference(Border.BorderBrushProperty, "TextBrush");
            var root = new System.Windows.Shapes.Path { Data = Geometry.Parse("M0,32 L4,30 L9,46 L18,0 L20,0"),
                Width = 20, Stretch = Stretch.Fill, StrokeThickness = 1.4, StrokeLineJoin = PenLineJoin.Round };
            root.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
            var panel = new DockPanel();
            panel.Children.Add(root);
            panel.Children.Add(radicand);
            return panel;
        }
        int depth = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            if (text[i] == ')') depth--;
            if (depth == 0 && text[i] is '=' or '+' or '−')
                return Row(Layout(text[..i].Trim()), MathText($"  {text[i]}  "), Layout(text[(i+1)..].Trim()));
        }
        const string scale = " × 10⁶";
        if (text.EndsWith(scale)) return Row(Layout(text[..^scale.Length]), MathText(scale));
        int slash = text.IndexOf(" / ", StringComparison.Ordinal);
        if (slash < 0) return MathText(text);
        var numerator = MathText(text[..slash]);
        var bottom = text[(slash+3)..];
        var denominator = MathText(bottom.StartsWith('(') && bottom.EndsWith(')') ? bottom[1..^1] : bottom);
        numerator.HorizontalAlignment = denominator.HorizontalAlignment = HorizontalAlignment.Center;
        var line = new Border { Height = 1, Margin = new Thickness(-4,2,-4,2) };
        line.SetResourceReference(Border.BackgroundProperty, "TextBrush");
        return new StackPanel { Margin = new Thickness(5,0,5,0), Children = { numerator, line, denominator } };
    }
}
