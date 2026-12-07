using Microsoft.UI.Xaml.Markup;

namespace TagShelf.App.Resources;

/// <summary>
/// XAML markup extension for looking up localized strings from <see cref="Strings"/>
/// (e.g. <c>Text="{res:Loc Key=AppName}"</c>).
/// </summary>
[MarkupExtensionReturnType(ReturnType = typeof(string))]
public sealed class LocExtension : MarkupExtension
{
    public string Key { get; set; } = string.Empty;

    protected override object ProvideValue()
    {
        if (string.IsNullOrEmpty(Key)) return string.Empty;
        return Strings.ResourceManager.GetString(Key, Strings.Culture) ?? Key;
    }
}
