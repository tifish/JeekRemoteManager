using System.Collections.Specialized;
using JeekRemoteManager.ViewModels;

namespace JeekRemoteManager.Tests;

public sealed class BulkObservableCollectionTests
{
    [Fact]
    public void Range_operations_notify_once_per_change_and_ignore_empty_ranges()
    {
        var collection = new BulkObservableCollection<string>();
        collection.ReplaceAll(["a", "e"]);

        var events = new List<NotifyCollectionChangedEventArgs>();
        collection.CollectionChanged += (_, e) => events.Add(e);

        collection.InsertRange(1, ["b", "c", "d"]);

        Assert.Equal(["a", "b", "c", "d", "e"], collection);
        var evt = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Add, evt.Action);
        Assert.Equal(1, evt.NewStartingIndex);
        Assert.Equal(["b", "c", "d"], evt.NewItems!.Cast<string>());
        Assert.Null(evt.OldItems);
        Assert.Equal(-1, evt.OldStartingIndex);

        events.Clear();
        collection.RemoveRange(1, 3);
        Assert.Equal(["a", "e"], collection);
        evt = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Remove, evt.Action);
        Assert.Equal(1, evt.OldStartingIndex);
        Assert.Equal(["b", "c", "d"], evt.OldItems!.Cast<string>());
        Assert.Null(evt.NewItems);
        Assert.Equal(-1, evt.NewStartingIndex);

        events.Clear();
        collection.InsertRange(1, []);
        Assert.Empty(events);
        Assert.Equal(["a", "e"], collection);

        events.Clear();
        collection.RemoveRange(1, 0);
        Assert.Empty(events);
        Assert.Equal(["a", "e"], collection);
    }
}
