using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace NbaQuant
{
    // Road-underdog flag (2026-12-19, user asked for it). Road underdogs won more often than their moneyline implied in November and
    // December of both 2025-26 and 2026-27, once both teams had played 10 games; more so when the underdog's recent form had improved
    // 10 to 20 points a game more than the favorite's. Last season it stopped paying in the new year, so the flag rests from January 1.
    // Information only: it never moves a win chance. It was found after looking at about 40 patterns, so the record that counts is the
    // one from the day the flag was added. Every game is judged with earlier games only.
    static class Underdogs
    {
        public const int MinGames = 10; public const double HotLo = 10, HotHi = 20; public const string Added = "2026-12-19";

        public class Row
        {
            public string Date, Team, Opp; public double Ml, Implied, Gap; public bool Won;
            public bool Hot { get { return IsHot(Gap); } }
            public double Units { get { return !Won ? -1 : Ml > 0 ? Ml / 100 : 100 / -Ml; } }
        }
        class Line { public string Date, Home, Away; public int Margin; public double MlH, MlA; }

        public static bool IsHot(double gap) { return gap >= HotLo && gap < HotHi; }
        public static bool InSeason(string date) { string m = date.Substring(5, 2); return m == "10" || m == "11" || m == "12"; }
        // how much a team's last 5 margins improved on the games before them, in points a game
        static double Swing(List<double> m) { int k = m.Count - 5; return m.Skip(k).Average() - m.Take(k).Average(); }
        static bool Priced(double ml) { return !double.IsNaN(ml) && Math.Abs(ml) >= 100; }
        static double AwayShare(double mlH, double mlA) { double h = U.ImpliedProb(mlH), a = U.ImpliedProb(mlA); return a / (a + h); }

        // margins per team, oldest game first, from games before a date
        static Dictionary<string, List<double>> History(IEnumerable<Line> games, string before)
        {
            var h = new Dictionary<string, List<double>>();
            foreach (var g in games.Where(x => string.CompareOrdinal(x.Date, before) < 0).OrderBy(x => x.Date, StringComparer.Ordinal)) Add(h, g);
            return h;
        }
        static void Add(Dictionary<string, List<double>> h, Line g)
        {
            List<double> l; if (!h.TryGetValue(g.Home, out l)) h[g.Home] = l = new List<double>(); l.Add(g.Margin);
            if (!h.TryGetValue(g.Away, out l)) h[g.Away] = l = new List<double>(); l.Add(-g.Margin);
        }
        static bool Ready(Dictionary<string, List<double>> h, string a, string b)
        {
            List<double> x, y; return h.TryGetValue(a, out x) && h.TryGetValue(b, out y) && x.Count >= MinGames && y.Count >= MinGames;
        }

        // every road underdog in a season, with the form gap as it stood before the game
        static List<Row> Walk(List<Line> games)
        {
            var h = new Dictionary<string, List<double>>(); var res = new List<Row>();
            foreach (var g in games.OrderBy(x => x.Date, StringComparer.Ordinal))   // a team plays once a day, so games of one date cannot leak into each other
            {
                if (g.Margin != 0 && Priced(g.MlH) && Priced(g.MlA) && Ready(h, g.Away, g.Home))
                {
                    double p = AwayShare(g.MlH, g.MlA);
                    if (p < 0.5) res.Add(new Row { Date = g.Date, Team = g.Away, Opp = g.Home, Ml = g.MlA, Implied = p, Won = g.Margin < 0, Gap = Swing(h[g.Away]) - Swing(h[g.Home]) });
                }
                Add(h, g);
            }
            return res;
        }

        static List<Line> ThisSeason()
        {
            // the price saved before tip-off, or ESPN's when none was saved
            return Bank.Games.Select(g =>
            {
                double h, a; if (!LinesRecord.Moneyline(g.Id, out h, out a)) { h = g.DkMlH; a = g.DkMlA; }
                return new Line { Date = g.Date, Home = g.Home, Away = g.Away, Margin = g.HomePts - g.AwayPts, MlH = h, MlA = a };
            }).ToList();
        }
        static List<Line> LastSeason()
        {
            string p = Program.P(@"data\static\hist_2526.csv"); if (!File.Exists(p)) return new List<Line>();
            return U.ReadCsv(p).Skip(1).Where(r => r.Length >= 14 && r[13] == "reg").Select(r => new Line { Date = r[0].Substring(0, 4) + "-" + r[0].Substring(4, 2) + "-" + r[0].Substring(6, 2),
                Away = r[1], Home = r[2], Margin = (int)(U.D(r[4]) - U.D(r[3])), MlH = U.D(r[7], double.NaN), MlA = U.D(r[8], double.NaN) }).ToList();
        }

        static Dictionary<string, object> O(params object[] kv) { var d = new Dictionary<string, object>(); for (int i = 0; i + 1 < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1]; return d; }
        static Dictionary<string, object> Rec(string key, string label, IEnumerable<Row> rows)
        {
            var l = rows.ToList();
            return O("key", key, "label", label, "n", l.Count, "won", l.Count(x => x.Won), "exp", Math.Round(l.Sum(x => x.Implied), 1), "units", Math.Round(l.Sum(x => x.Units), 1));
        }
        static List<Dictionary<string, object>> Records(bool hot)
        {
            var last = Walk(LastSeason()).Where(x => !hot || x.Hot).ToList(); var now = Walk(ThisSeason()).Where(x => !hot || x.Hot).ToList();
            var res = new List<Dictionary<string, object>>
            {
                Rec("last", "2025-26, Nov-Dec", last.Where(x => InSeason(x.Date))),
                Rec("lastLate", "2025-26, Jan-Apr", last.Where(x => !InSeason(x.Date))),
                Rec("found", "2026-27, before Dec 19", now.Where(x => string.CompareOrdinal(x.Date, Added) < 0)),
                Rec("since", "2026-27, since Dec 19", now.Where(x => string.CompareOrdinal(x.Date, Added) >= 0 && InSeason(x.Date)))
            };
            var late = now.Where(x => !InSeason(x.Date)).ToList();
            if (late.Count > 0) res.Add(Rec("late", "2026-27, from January", late));
            return res;
        }

        // the flagged teams on a slate, at the prices and win chances of this run (banned teams are never flagged)
        public static List<Dictionary<string, object>> Slate(string date)
        {
            var res = new List<Dictionary<string, object>>(); if (!InSeason(date)) return res;
            var h = History(ThisSeason(), date); var banned = new HashSet<string>(Ban.List().Select(b => b.Team));
            foreach (var g in Program.Games)
            {
                string a = g.Def.Away, b = g.Def.Home; var dk = g.Def.DK;
                if (dk == null || !Priced(dk.MlH) || !Priced(dk.MlA) || !Ready(h, a, b) || banned.Contains(a) || banned.Contains(b)) continue;
                double p = AwayShare(dk.MlH, dk.MlA); if (p >= 0.5) continue;
                double sa = Swing(h[a]), sh = Swing(h[b]), gap = sa - sh;
                res.Add(O("team", a, "opp", b, "tip", g.Def.Tip ?? "", "ml", dk.MlA, "need", Math.Round(U.ImpliedProb(dk.MlA), 4), "model", Math.Round(1 - g.WinH, 4),
                    "swing", Math.Round(sa, 1), "oppSwing", Math.Round(sh, 1), "gap", Math.Round(gap, 1), "hot", IsHot(gap)));
            }
            return res;
        }

        public static object Json(string date)
        {
            return O("active", InSeason(date), "minGames", MinGames, "hotLo", HotLo, "hotHi", HotHi, "added", Added, "tonight", Slate(date), "all", Records(false), "hot", Records(true));
        }

        public static string Text()
        {
            var sb = new StringBuilder("ROAD UNDERDOGS against the price (both teams 10+ games; information only, win chances unchanged)" + Environment.NewLine);
            foreach (bool hot in new[] { false, true })
            {
                sb.AppendLine(hot ? "  Underdog's last-5 form improved 10 to 20 points a game more than the favorite's:" : "  Every road underdog:");
                foreach (var r in Records(hot))
                {
                    int n = (int)r["n"], w = (int)r["won"];
                    sb.AppendLine(n == 0 ? "    " + r["label"] + ": no games yet" : string.Format(U.IC, "    {0}: {1}-{2}, {3:0.0}% won, price implied {4:0.0}%, {5:+0.0;-0.0} units", r["label"], w, n - w, 100.0 * w / n, 100 * (double)r["exp"] / n, r["units"]));
                }
            }
            return sb.ToString();
        }
    }
}
