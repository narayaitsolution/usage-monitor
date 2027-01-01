using System;
using System.Collections.Generic;
using System.Linq;

namespace UsageMonitor
{
    static class AccountOrder
    {
        public static List<string> Apply(string stored, IEnumerable<string> defaults)
        {
            var remaining = new HashSet<string>(defaults, StringComparer.Ordinal);
            var result = new List<string>();
            if (!string.IsNullOrEmpty(stored) && stored.Length <= 2048)
                foreach (string id in stored.Split(','))
                    if (remaining.Remove(id)) result.Add(id);
            foreach (string id in defaults)
                if (remaining.Remove(id)) result.Add(id);
            return result;
        }

        public static List<string> Move(IList<string> order, IList<string> available, string id, int target)
        {
            var moved = available.ToList();
            int source = moved.IndexOf(id);
            if (source < 0 || target < 0 || target >= moved.Count || source == target)
                return order.ToList();

            moved.RemoveAt(source);
            moved.Insert(target, id);
            var availableIds = new HashSet<string>(available, StringComparer.Ordinal);
            int position = 0;
            return order.Select(entry => availableIds.Contains(entry) ? moved[position++] : entry).ToList();
        }

        public static bool MayDelete(string id, bool shown)
        {
            if (shown || id == null) return false;
            if (id == "router") return true;
            Guid account;
            return id.Length == 36 && id.StartsWith("web-", StringComparison.Ordinal)
                && Guid.TryParseExact(id.Substring(4), "N", out account);
        }
    }
}
