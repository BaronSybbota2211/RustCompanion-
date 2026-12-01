using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;

namespace RustCompanion.App;

/// <summary>Присоединяемое свойство: ListBox сам прокручивается к последней добавленной строке (консоль сервера).</summary>
public static class AutoScroll
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached("Enabled", typeof(bool), typeof(AutoScroll), new PropertyMetadata(false, OnChanged));
    public static bool GetEnabled(DependencyObject o) => (bool)o.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject o, bool v) => o.SetValue(EnabledProperty, v);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox lb || e.NewValue is not true) return;
        ((INotifyCollectionChanged)lb.Items).CollectionChanged += (_, a) =>
        {
            if (a.Action == NotifyCollectionChangedAction.Add && lb.Items.Count > 0) lb.ScrollIntoView(lb.Items[lb.Items.Count - 1]);
        };
    }
}
