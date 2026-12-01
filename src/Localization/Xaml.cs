using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Markup;

namespace DualRigControl.Localization;

/// <summary>Nei file XAML: <c>Text="{l:T 'Collega'}"</c>.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension : MarkupExtension
{
    public TExtension()
    {
    }

    public TExtension(string text) => Text = text;

    [ConstructorArgument("text")]
    public string Text { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) => L.T(Text);
}

/// <summary>Mostra tradotto un valore che nel programma e nelle impostazioni resta in italiano.</summary>
public sealed class TranslateConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string text ? L.T(text) : value ?? "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
