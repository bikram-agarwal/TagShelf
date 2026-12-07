using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace TagShelf.App.ViewModels;

/// <summary>
/// An <see cref="ObservableCollection{T}"/> that can swap its whole content for a single change notification (a reset)
/// instead of one per item — what a view needs when none of the old items survives, e.g. after a rescan made new ones.
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public BulkObservableCollection()
    {
    }

    public BulkObservableCollection(IEnumerable<T> items) : base(items)
    {
    }

    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        var replacement = items.ToList();   // `items` may be a view of this very collection
        Items.Clear();
        foreach (var item in replacement)
        {
            Items.Add(item);
        }
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
