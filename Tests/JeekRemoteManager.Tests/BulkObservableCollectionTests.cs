using System.Collections.Specialized;
using JeekRemoteManager.ViewModels;

namespace JeekRemoteManager.Tests;

public sealed class BulkObservableCollectionTests
{
    [Fact]
    public void InsertRange_emits_single_Add_notification_with_all_items()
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
        Assert.NotNull(evt.NewItems);
        Assert.Equal(3, evt.NewItems!.Count);
        Assert.Equal("b", evt.NewItems[0]);
        Assert.Equal("d", evt.NewItems[2]);
    }

    [Fact]
    public void RemoveRange_emits_single_Remove_notification_with_removed_items()
    {
        var collection = new BulkObservableCollection<string>();
        collection.ReplaceAll(["a", "b", "c", "d", "e"]);

        var events = new List<NotifyCollectionChangedEventArgs>();
        collection.CollectionChanged += (_, e) => events.Add(e);

        collection.RemoveRange(1, 3);

        Assert.Equal(["a", "e"], collection);
        var evt = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Remove, evt.Action);
        Assert.Equal(1, evt.OldStartingIndex);
        Assert.NotNull(evt.OldItems);
        Assert.Equal(3, evt.OldItems!.Count);
        Assert.Equal("b", evt.OldItems[0]);
        Assert.Equal("d", evt.OldItems[2]);
    }

    [Fact]
    public void Empty_InsertRange_and_RemoveRange_emit_no_notifications()
    {
        var collection = new BulkObservableCollection<string>();
        collection.ReplaceAll(["a", "b"]);

        var events = new List<NotifyCollectionChangedEventArgs>();
        collection.CollectionChanged += (_, e) => events.Add(e);

        collection.InsertRange(1, []);
        collection.RemoveRange(1, 0);

        Assert.Empty(events);
        Assert.Equal(["a", "b"], collection);
    }
}
