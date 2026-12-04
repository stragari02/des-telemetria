using Microsoft.UI.Xaml.Markup;

namespace DesTelemetria;

/// <summary>
/// Translated text in XAML: <c>Text="{local:Tr Text='Scan apps'}"</c>. The value is read when the
/// element is created, so views are rebuilt when the language changes (MainWindow does it).
/// Do not use apostrophes inside Text: XAML uses them to delimit the value.
/// (It is not called T because that would hide the T() function in the whole namespace.)
/// </summary>
[MarkupExtensionReturnType(ReturnType = typeof(string))]
public sealed class Tr : MarkupExtension
{
    public string Text { get; set; } = "";
    protected override object ProvideValue() => Core.Lang.T(Text);
}
