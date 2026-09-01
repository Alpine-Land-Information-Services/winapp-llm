namespace WinApp.Llm.Core;

internal static class SnapshotDiffer
{
    public static SnapshotDiff Compute(
        SnapshotDocument before,
        SnapshotDocument after,
        DiffOptions options)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(options);

        var unmatchedBefore = before.Elements.ToHashSet();
        var unmatchedAfter = after.Elements.ToHashSet();
        var pairs = new List<ElementPair>();

        PairUnique(
            unmatchedBefore,
            unmatchedAfter,
            element => element.Ref,
            StringComparer.OrdinalIgnoreCase,
            pairs);
        PairUnique(
            unmatchedBefore,
            unmatchedAfter,
            element => element.StructuralKey,
            StringComparer.Ordinal,
            pairs);
        PairUnique(
            unmatchedBefore,
            unmatchedAfter,
            BuildPositionKey,
            StringComparer.Ordinal,
            pairs);

        var changes = pairs
            .SelectMany(pair => Compare(pair.Before, pair.After, options.IncludeGeometry))
            .OrderBy(change => ChangePriority(change.Field))
            .ThenBy(change => change.Ref, StringComparer.OrdinalIgnoreCase)
            .ThenBy(change => change.Field, StringComparer.Ordinal)
            .ToList();
        var added = unmatchedAfter
            .OrderBy(element => element.Ref, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var removed = unmatchedBefore
            .OrderBy(element => element.Ref, StringComparer.OrdinalIgnoreCase)
            .Select(element => new RemovedElement(element, IsPossiblyUnrealized(element)))
            .ToList();

        var beforeWindows = before.Windows.ToDictionary(window => window.Hwnd);
        var afterWindows = after.Windows.ToDictionary(window => window.Hwnd);
        var windowDiff = new WindowDiff(
            after.Windows.Where(window => !beforeWindows.ContainsKey(window.Hwnd)).ToArray(),
            before.Windows.Where(window => !afterWindows.ContainsKey(window.Hwnd)).ToArray());

        return new SnapshotDiff
        {
            Added = added,
            Removed = removed,
            Changed = changes,
            Windows = windowDiff,
        };
    }

    private static void PairUnique(
        HashSet<ElementSnapshot> before,
        HashSet<ElementSnapshot> after,
        Func<ElementSnapshot, string> keySelector,
        IEqualityComparer<string> comparer,
        ICollection<ElementPair> destination)
    {
        var beforeGroups = before.GroupBy(keySelector, comparer).ToDictionary(group => group.Key, group => group.ToArray(), comparer);
        var afterGroups = after.GroupBy(keySelector, comparer).ToDictionary(group => group.Key, group => group.ToArray(), comparer);

        foreach (var (key, beforeMatches) in beforeGroups)
        {
            if (beforeMatches.Length != 1
                || !afterGroups.TryGetValue(key, out var afterMatches)
                || afterMatches.Length != 1)
            {
                continue;
            }

            var left = beforeMatches[0];
            var right = afterMatches[0];
            before.Remove(left);
            after.Remove(right);
            destination.Add(new ElementPair(left, right));
        }
    }

    private static string BuildPositionKey(ElementSnapshot element) =>
        string.Join('\u001f',
        [
            element.Hwnd.ToString(System.Globalization.CultureInfo.InvariantCulture),
            element.Type,
            element.AutomationId ?? "",
            element.ClassName ?? "",
            element.ParentType ?? "",
            string.Join('>', element.AncestorPath),
            element.Bounds is { Length: >= 2 }
                ? element.Bounds[0].ToString("R", System.Globalization.CultureInfo.InvariantCulture)
                : "",
            element.Bounds is { Length: >= 2 }
                ? element.Bounds[1].ToString("R", System.Globalization.CultureInfo.InvariantCulture)
                : "",
        ]);

    private static int ChangePriority(string field) => field switch
    {
        "value" => 0,
        "toggleState" => 1,
        "expandState" => 2,
        "enabled" => 3,
        "offscreen" => 4,
        "name" => 5,
        _ => 6,
    };

    private static IEnumerable<ElementFieldChange> Compare(
        ElementSnapshot before,
        ElementSnapshot after,
        bool includeGeometry)
    {
        foreach (var change in Changed(before, after, "type", before.Type, after.Type)) yield return change;
        foreach (var change in Changed(before, after, "name", before.Name, after.Name)) yield return change;
        foreach (var change in Changed(before, after, "automationId", before.AutomationId, after.AutomationId)) yield return change;
        foreach (var change in Changed(before, after, "className", before.ClassName, after.ClassName)) yield return change;
        foreach (var change in Changed(before, after, "enabled", before.Enabled, after.Enabled)) yield return change;
        foreach (var change in Changed(before, after, "offscreen", before.Offscreen, after.Offscreen)) yield return change;
        foreach (var change in Changed(before, after, "value", before.Value, after.Value)) yield return change;
        foreach (var change in Changed(before, after, "toggleState", before.ToggleState, after.ToggleState)) yield return change;
        foreach (var change in Changed(before, after, "expandState", before.ExpandState, after.ExpandState)) yield return change;
        foreach (var change in Changed(before, after, "scrollDirection", before.ScrollDirection, after.ScrollDirection)) yield return change;
        foreach (var change in Changed(before, after, "invokable", before.Invokable, after.Invokable)) yield return change;
        foreach (var change in Changed(before, after, "hasMoreChildren", before.HasMoreChildren, after.HasMoreChildren)) yield return change;

        if (includeGeometry && !BoundsEqual(before.Bounds, after.Bounds))
        {
            yield return NewChange(before, after, "bounds", before.Bounds, after.Bounds);
        }
    }

    private static IEnumerable<ElementFieldChange> Changed<T>(
        ElementSnapshot before,
        ElementSnapshot after,
        string field,
        T left,
        T right)
    {
        if (!EqualityComparer<T>.Default.Equals(left, right))
        {
            yield return NewChange(before, after, field, left, right);
        }
    }

    private static ElementFieldChange NewChange(
        ElementSnapshot before,
        ElementSnapshot after,
        string field,
        object? left,
        object? right) =>
        new(after.Ref, after.Type, after.Name ?? before.Name, field, left, right);

    private static bool BoundsEqual(double[]? left, double[]? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        return left is not null
            && right is not null
            && left.AsSpan().SequenceEqual(right);
    }

    private static bool IsPossiblyUnrealized(ElementSnapshot element)
    {
        if (element.ParentType is "Tree" or "List" or "DataGrid")
        {
            return true;
        }

        return element.Type is "TreeItem" or "ListItem" or "DataItem"
            && element.AncestorPath.Any(segment =>
                segment.StartsWith("Tree:", StringComparison.Ordinal)
                || segment.StartsWith("List:", StringComparison.Ordinal)
                || segment.StartsWith("DataGrid:", StringComparison.Ordinal));
    }

    private sealed record ElementPair(ElementSnapshot Before, ElementSnapshot After);
}
