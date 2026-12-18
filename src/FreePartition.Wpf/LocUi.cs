using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using FreePartition.Core.Localization;

namespace FreePartition.Wpf;

/// <summary>
/// Translates the fixed texts of a window (titles, headers, button and label text, tool tips) after XAML has loaded them,
/// using the English text as the key. Texts built in code call <see cref="Loc.T(string)"/> themselves.
/// Elements whose <c>Tag</c> is <c>"noloc"</c> (and everything under them) are left alone.
/// </summary>
internal static class LocUi
{
    public const string NoLoc = "noloc";

    public static void Apply(DependencyObject root)
    {
        if (Loc.Code == "en") return;
        Walk(root);
    }

    private static void Walk(DependencyObject node)
    {
        if (node is FrameworkElement { Tag: NoLoc }) return;

        switch (node)
        {
            case Window w: w.Title = Tr(w.Title); break;
            case TextBlock tb: TranslateInlines(tb.Inlines); break;
            case HeaderedItemsControl hic when hic.Header is string h && !IsBound(hic, HeaderedItemsControl.HeaderProperty):
                hic.Header = Tr(h); break;
            case HeaderedContentControl hcc when hcc.Header is string h && !IsBound(hcc, HeaderedContentControl.HeaderProperty):
                hcc.Header = Tr(h); break;
        }

        if (node is ContentControl { Content: string c } cc && node is not Window && !IsBound(cc, ContentControl.ContentProperty))
            cc.Content = Tr(c);

        if (node is ListView { View: GridView gv })
            foreach (var col in gv.Columns)
                if (col.Header is string ch) col.Header = Tr(ch);
        if (node is DataGrid dg)
            foreach (var col in dg.Columns)
                if (col.Header is string dh) col.Header = Tr(dh);

        if (node is FrameworkElement fe)
        {
            if (fe.ToolTip is string tip && !IsBound(fe, FrameworkElement.ToolTipProperty)) fe.ToolTip = Tr(tip);
            else if (fe.ToolTip is DependencyObject tipObj) Walk(tipObj);
            if (fe.ContextMenu is { } menu) Walk(menu);
        }

        foreach (object child in LogicalTreeHelper.GetChildren(node).Cast<object>().ToList())
            if (child is DependencyObject d) Walk(d);
    }

    private static void TranslateInlines(InlineCollection inlines)
    {
        foreach (Inline inline in inlines.ToList())   // copy: changing Run.Text modifies the collection
        {
            if (inline is Run run) run.Text = Tr(run.Text);
            else if (inline is Span span) TranslateInlines(span.Inlines);
        }
    }

    private static bool IsBound(DependencyObject d, DependencyProperty p) => BindingOperations.IsDataBound(d, p);

    /// <summary>Icon glyphs and other text without a letter are never translated.</summary>
    private static string Tr(string text) => text.Any(char.IsLetter) ? Loc.T(text) : text;
}
