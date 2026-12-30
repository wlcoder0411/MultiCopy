using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace MultiCopy.Infrastructure;

/// <summary>
/// 支持整批替换的 ObservableCollection：整批替换只发一次 Reset，引用序列未变时不发任何通知。
/// 避免 Rows.Clear() + 逐项 Add() 产生 N+1 次 CollectionChanged（以及对应的容器生成器操作与回调排程）。
/// </summary>
public sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IReadOnlyList<T> items)
    {
        if (Count == items.Count)
        {
            bool same = true;
            for (int i = 0; i < items.Count; i++)
            {
                if (!ReferenceEquals(this[i], items[i])) { same = false; break; }
            }
            if (same) return;
        }

        Items.Clear();
        for (int i = 0; i < items.Count; i++) Items.Add(items[i]);

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
