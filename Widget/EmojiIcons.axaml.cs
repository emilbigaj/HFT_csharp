using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Widget;

/// The menus' icons: a drawing per emoji, keyed by it, so a desk and a phone draw the same one whatever fonts they have. UI thread, cold path.
public sealed partial class EmojiIcons : ResourceDictionary
{
    public EmojiIcons() => AvaloniaXamlLoader.Load(this);
}
