using System;
using System.Collections.Generic;
using System.Linq;
using RdpManager.Models;

namespace RdpManager.Core
{
    /// <summary>
    /// Kolejność serwerów WEWNĄTRZ grupy na liście (#286). „Manual" = kolejność z pliku (przeciąganie),
    /// „Name" = alfabetycznie, z liczbami po wartości (SRV2 przed SRV10), „Recent" = ostatnio używane
    /// na górze, nieużywane dalej w kolejności ręcznej. Sortowanie jest stabilne.
    /// </summary>
    public static class ServerSort
    {
        public const string Manual = "Manual";
        public const string Name = "Name";
        public const string Recent = "Recent";

        public static List<ServerInfo> Apply(IEnumerable<ServerInfo> servers, string mode, IList<string> recentIds)
        {
            var list = servers.ToList();
            if (mode == Name)
                return list.OrderBy(s => Label(s), NaturalComparer.Instance).ToList();
            if (mode == Recent)
            {
                var rank = new Dictionary<string, int>();
                if (recentIds != null)
                    for (int i = 0; i < recentIds.Count; i++)
                        if (recentIds[i] != null && !rank.ContainsKey(recentIds[i])) rank[recentIds[i]] = i;
                return list.OrderBy(s => s.Id != null && rank.TryGetValue(s.Id, out var r) ? r : int.MaxValue).ToList();
            }
            return list;
        }

        /// <summary>Tekst, po którym sortujemy: nazwa, a bez nazwy host (tak jak wiersz na liście).</summary>
        public static string Label(ServerInfo s)
            => string.IsNullOrWhiteSpace(s?.Name) ? (s?.Host ?? "") : s.Name;

        /// <summary>Porównanie „naturalne": bez wielkości liter, wg kultury, ciągi cyfr po wartości liczbowej.</summary>
        public sealed class NaturalComparer : IComparer<string>
        {
            public static readonly NaturalComparer Instance = new NaturalComparer();

            public int Compare(string x, string y)
            {
                x ??= ""; y ??= "";
                int i = 0, j = 0;
                while (i < x.Length && j < y.Length)
                {
                    if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
                    {
                        int si = i, sj = j;
                        while (i < x.Length && char.IsDigit(x[i])) i++;
                        while (j < y.Length && char.IsDigit(y[j])) j++;
                        string a = x.Substring(si, i - si).TrimStart('0'), b = y.Substring(sj, j - sj).TrimStart('0');
                        if (a.Length != b.Length) return a.Length.CompareTo(b.Length);
                        int c = string.CompareOrdinal(a, b);
                        if (c != 0) return c;
                    }
                    else
                    {
                        int si = i, sj = j;
                        while (i < x.Length && !char.IsDigit(x[i])) i++;
                        while (j < y.Length && !char.IsDigit(y[j])) j++;
                        int c = string.Compare(x.Substring(si, i - si), y.Substring(sj, j - sj),
                                               StringComparison.CurrentCultureIgnoreCase);
                        if (c != 0) return c;
                    }
                }
                return (x.Length - i).CompareTo(y.Length - j);
            }
        }
    }
}
