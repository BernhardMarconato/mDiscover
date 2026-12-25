namespace mDiscover.Core.Collections;

using System.Collections.ObjectModel;

/// <summary>
/// Extension methods for <see cref="ObservableCollection{T}"/> supporting non-destructive delta synchronizations.
/// </summary>
public static class ObservableCollectionExtensions
{
    extension<T>(ObservableCollection<T> current)
    {
        /// <summary>
        /// Synchronizes an <see cref="ObservableCollection{T}"/> with a desired list using minimal fine-grained
        /// mutations (RemoveAt, Insert, Move), preserving unchanged items and enabling smooth UI animations.
        /// </summary>
        /// <param name="desired">The desired ordered sequence of items.</param>
        /// <param name="equalityComparer">Optional equality comparer for items.</param>
        /// <returns><see langword="true"/> if changes were made; otherwise, <see langword="false"/>.</returns>
        public bool SyncTo(IList<T> desired, IEqualityComparer<T>? equalityComparer = null)
        {
            ArgumentNullException.ThrowIfNull(current);
            ArgumentNullException.ThrowIfNull(desired);

            equalityComparer ??= EqualityComparer<T>.Default;
            var modified = false;

            // Quick equality check: if sequences are already identical, do nothing
            if (current.Count == desired.Count)
            {
                var identical = true;
                for (var k = 0; k < current.Count; k++)
                {
                    if (!equalityComparer.Equals(current[k], desired[k]))
                    {
                        identical = false;
                        break;
                    }
                }

                if (identical)
                    return false;
            }

            // Fast path when current collection is empty
            if (current.Count == 0)
            {
                if (desired.Count == 0)
                    return false;

                for (var i = 0; i < desired.Count; i++)
                {
                    current.Add(desired[i]);
                }

                return true;
            }

            // Step 1: Remove items that no longer exist in the desired list
            var desiredSet = new HashSet<T>(desired, equalityComparer);
            for (var i = current.Count - 1; i >= 0; i--)
            {
                if (!desiredSet.Contains(current[i]))
                {
                    current.RemoveAt(i);
                    modified = true;
                }
            }

            // Track remaining items in O(1) so new insertions skip linear scans completely
            var currentSet = new HashSet<T>(current, equalityComparer);

            // Step 2: Insert or reposition items to match desired list
            for (var targetIndex = 0; targetIndex < desired.Count; targetIndex++)
            {
                var item = desired[targetIndex];

                if (!currentSet.Contains(item))
                {
                    // New item: Insert at exact target index (triggers Add event)
                    current.Insert(targetIndex, item);
                    currentSet.Add(item);
                    modified = true;
                    continue;
                }

                // O(1) fast path when item is already in its target position
                if (targetIndex < current.Count && equalityComparer.Equals(current[targetIndex], item))
                {
                    continue;
                }

                // Existing item moved: find it after targetIndex (indices < targetIndex are already matched)
                var currentIndex = -1;
                for (var j = targetIndex + 1; j < current.Count; j++)
                {
                    if (equalityComparer.Equals(current[j], item))
                    {
                        currentIndex = j;
                        break;
                    }
                }

                if (currentIndex != -1)
                {
                    current.Move(currentIndex, targetIndex);
                    modified = true;
                }
            }

            return modified;
        }
    }
}
