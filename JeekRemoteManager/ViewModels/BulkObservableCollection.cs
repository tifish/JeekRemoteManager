using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace JeekRemoteManager.ViewModels;

/// <summary>
/// ObservableCollection with bulk replace, insert, and remove operations so large
/// virtualized list updates emit a single collection-change notification instead of
/// one Add/Remove per item.
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items)
            Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void InsertRange(int index, IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if ((uint)index > (uint)Items.Count)
            throw new ArgumentOutOfRangeException(nameof(index));
        if (items.Count == 0)
            return;

        CheckReentrancy();
        if (Items is List<T> list)
        {
            list.InsertRange(index, items);
        }
        else
        {
            for (var i = 0; i < items.Count; i++)
                Items.Insert(index + i, items[i]);
        }

        IList changed = items is IList asList ? asList : new List<T>(items);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Add,
            changed,
            index));
    }

    public void RemoveRange(int index, int count)
    {
        if (index < 0 || index > Items.Count)
            throw new ArgumentOutOfRangeException(nameof(index));
        if (count < 0 || index + count > Items.Count)
            throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0)
            return;

        CheckReentrancy();
        var removed = new List<T>(count);
        for (var i = 0; i < count; i++)
            removed.Add(Items[index + i]);

        if (Items is List<T> list)
        {
            list.RemoveRange(index, count);
        }
        else
        {
            for (var i = 0; i < count; i++)
                Items.RemoveAt(index);
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Remove,
            removed,
            index));
    }
}
