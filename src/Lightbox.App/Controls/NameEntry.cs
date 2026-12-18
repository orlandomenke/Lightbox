using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Lightbox.App.Controls;

/// <summary>
/// How every box that asks for a name behaves when it appears: it takes the
/// caret, and the name it offers is selected so typing replaces it.
/// </summary>
/// <remarks>
/// <para>
/// Reported 2026-12-18: "make sure the default text is pre-selected so we can
/// directly overwrite the name". The offer is a suggestion — <c>Document 7</c>,
/// <c>Folder</c>, the name being changed — and an artist who wants another one
/// should not have to clear it first. The palette's rename box already did
/// this on its own; this is that behaviour, once, for every name box.
/// </para>
/// <para>
/// <b>B107 is the one exception, and it is kept.</b> A document made inside a
/// folder is offered the folder's stem, <c>Knight - </c>, which is the start of
/// the name rather than a name: typing continues it. So an offer that ends in
/// the separator selects nothing and puts the caret after it.
/// </para>
/// <para>
/// <b>Deferred to a post</b>, for the palette's reason: a rename chosen from a
/// menu runs while the flyout is closing, and the flyout hands focus back as it
/// goes — after any focus taken synchronously here.
/// </para>
/// </remarks>
public static class NameEntry
{
    /// <summary>The separator a folder stem ends in — <c>ProjectViewModel.NameSeparator</c>.</summary>
    private const string StemSeparator = " - ";

    /// <summary>
    /// Set on a name <see cref="TextBox"/> to focus it and select its offer
    /// whenever it is shown — when it is first attached visible, and each time
    /// it turns visible after that (an inline rename box).
    /// </summary>
    public static readonly AttachedProperty<bool> SelectOnShowProperty =
        AvaloniaProperty.RegisterAttached<TextBox, bool>("SelectOnShow", typeof(NameEntry));

    public static bool GetSelectOnShow(TextBox box) => box.GetValue(SelectOnShowProperty);

    public static void SetSelectOnShow(TextBox box, bool value) => box.SetValue(SelectOnShowProperty, value);

    static NameEntry()
    {
        SelectOnShowProperty.Changed.AddClassHandler<TextBox>((box, e) =>
        {
            if (e.NewValue is not true) return;
            box.AttachedToVisualTree += (_, _) => { if (box.IsEffectivelyVisible) Offer(box); };
            box.PropertyChanged += (_, args) =>
            {
                if (args.Property == Visual.IsVisibleProperty && args.NewValue is true) Offer(box);
            };
            if (TopLevel.GetTopLevel(box) is not null && box.IsEffectivelyVisible) Offer(box);
        });
    }

    /// <summary>
    /// The part of an offered name that typing should replace, as a selection
    /// range: all of it, or — for a folder stem — none of it, caret at the end.
    /// </summary>
    public static (int Start, int End) OfferedSelection(string? text)
    {
        var length = text?.Length ?? 0;
        return text is not null && text.EndsWith(StemSeparator, StringComparison.Ordinal)
            ? (length, length)
            : (0, length);
    }

    /// <summary>Apply <see cref="OfferedSelection"/> to a box, without moving focus.</summary>
    public static void SelectOffered(TextBox box)
    {
        var (start, end) = OfferedSelection(box.Text);
        box.SelectionStart = start;
        box.SelectionEnd = end;   // the caret follows the end; setting CaretIndex would clear the selection
    }

    /// <summary>Focus the box and select its offer, after whatever is taking focus now.</summary>
    public static void Offer(TextBox box) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!box.IsEffectivelyVisible) return;
            box.Focus();
            SelectOffered(box);
        });
}
