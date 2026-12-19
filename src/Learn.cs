using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace NbaQuant
{
    // Graded predictions from live (published) slates.
    static class Ledger
    {
        public static List<Pred> LoadAll()
        {
            var dir = Program.P("ledger");
            if (!Directory.Exists(dir)) return new List<Pred>();
            var all = Directory.GetFiles(dir, "graded_*.csv").OrderBy(f => f).SelectMany(Pred.Load).ToList();
            // the safest three are one team per game and at most three a night, at the last price before tip. Early runs
            // (Oct 28 to Nov 5) tagged extra picks, sometimes both sides of a game, so the tag is rebuilt from the prices.
            foreach (var day in all.Where(p => p.Kind == "ML").GroupBy(p => p.Date))
            {
                var top = day.GroupBy(p => p.GameId).Select(g => g.OrderByDescending(p => p.P).First()).OrderByDescending(p => p.P).Take(3).ToList();
                foreach (var p in day) if (p.Tag == "top3_ml") p.Tag = "";
                foreach (var p in top) p.Tag = "top3_ml";
            }
            return all;
        }

        public static string Summary()
        {
            var all = LoadAll();
            if (all.Count == 0) return "No graded live slates yet.";
            var dates = all.Select(p => p.Date).Distinct().Count();
            var ml = all.Where(p => p.Kind == "ML" && !p.Void && !double.IsNaN(p.Y)).ToList();
            var top = all.Where(p => p.Tag == "top3_ml" && !p.Void).ToList();
            var sgp = all.Where(p => p.Tag == "best_sgp" && !p.Void).ToList();
            string s = string.Format(U.IC, "Live track record: {0} graded slate(s).", dates);
            if (ml.Count > 0)
            {
                double b = ml.Average(x => (x.P - x.Y) * (x.P - x.Y));
                var mk = ml.Where(x => !double.IsNaN(x.PMarket)).ToList();
                s += string.Format(U.IC, " Moneyline Brier {0:0.000}{1}.", b, mk.Count == ml.Count ? string.Format(U.IC, " vs market {0:0.000}", mk.Average(x => (x.PMarket - x.Y) * (x.PMarket - x.Y))) : "");
            }
            if (top.Count > 0) s += string.Format(U.IC, " Top-3 ML picks {0}/{1}.", top.Count(x => x.Y >= 1), top.Count);
            if (sgp.Count > 0) s += string.Format(U.IC, " Best boost SGP {0}/{1}.", sgp.Count(x => x.Y >= 1), sgp.Count);
            return s;
        }

        public static string BiasNote()
        {
            var bt = Program.P(@"ledger\backtest_latest.csv");
            var src = File.Exists(bt) ? Pred.Load(bt) : LoadAll();
            var pl = src.Where(p => p.Kind == "PLAYER" && !p.Void && !double.IsNaN(p.Y) && (p.Stat == "PTS" || p.Stat == "REB" || p.Stat == "AST" || p.Stat == "3PM" || p.Stat == "PRA")).ToList();
            var means = src.Where(p => p.Kind == "MEAN" && p.Stat == "PTS" && !p.Void && !double.IsNaN(p.Actual)).ToList();
            if (pl.Count < 200) return "Player-prop calibration: not enough graded games yet to measure bias.";
            double mp = pl.Average(x => x.P), hr = pl.Average(x => x.Y);
            string s = string.Format(U.IC, "Player-prop calibration ({0}, {1:N0} threshold predictions): average predicted {2} vs observed {3}", File.Exists(bt) ? "walk-forward backtest" : "live ledger", pl.Count, U.Pct(mp), U.Pct(hr));
            if (means.Count > 0) s += string.Format(U.IC, "; projected points averaged {0:+0.00;-0.00} vs actual per player", means.Average(x => x.Mean - x.Actual));
            var stars = means.Where(x => x.Line >= 0.62).ToList();
            double starBias = stars.Count >= 30 ? stars.Average(x => x.Mean - x.Actual) : 0;
            if (stars.Count >= 30) s += string.Format(U.IC, " (high-usage players: {0:+0.00;-0.00}, n={1})", starBias, stars.Count);
            s += Math.Abs(hr - mp) > 0.02 || Math.Abs(starBias) > 1.0 ? ". The gap is large enough to matter: treat prop probabilities with caution and re-check after more games." : ". No material bias at this sample size, but the sample is still small.";
            return s;
        }
    }

    // Headline lists (top 5 of ~150 players by probability) carry a winner's-curse bias: the ranked picks hit less often than
    // their stated odds (25+ list: 42% vs 54% in the walk-forward backtest, 29% vs 50% live), while the same probabilities
    // are well calibrated across all players. Factor = (hits + 10) / (expected + 10) for the list's tag in the backtest,
    // shrunk toward 1 and applied to the displayed probability. The live record is the held-out check.
    static class TrackAdjust
    {
        static Dictionary<string, Tuple<double, int>> f;
        public static Tuple<double, int> Of(string tag)
        {
            if (f == null)
            {
                f = new Dictionary<string, Tuple<double, int>>();
                string bt = Program.P(@"ledger\backtest_latest.csv");
                if (File.Exists(bt))
                    foreach (var g in Pred.Load(bt).Where(p => !string.IsNullOrEmpty(p.Tag) && (p.Tag.StartsWith("top") || p.Tag == "erupt" || p.Tag == "dud") && !p.Void && !double.IsNaN(p.Y) && !double.IsNaN(p.P)).GroupBy(p => p.Tag))
                    {
                        double hits = g.Sum(x => x.Y), exp = g.Sum(x => x.P);
                        f[g.Key] = Tuple.Create(Math.Max(0.5, Math.Min(1.2, (hits + 10) / (exp + 10))), g.Count());
                    }
            }
            Tuple<double, int> v; return f.TryGetValue(tag, out v) ? v : Tuple.Create(1.0, 0);
        }
        public static double Adj(string tag, double p) { return Math.Min(0.99, p * Of(tag).Item1); }
    }

    class GameRec { public string Date, Game; public double MktMargin, ModelMargin, MktNoVig, Blend; public int HomeWon; public double Margin, Total, MktTotal, ModelTotal, PBlow; }

    static class Walk
    {
        public static List<GameRec> GameRecs = new List<GameRec>();

        // Accounting checks on every simulated game of a walk: player points must add up to the team score in each simulation,
        // minutes must come to 240 per team plus 25 per overtime, and no ladder may give a higher rung a better chance.
        public static long ChkSims, ChkPtsBad, ChkLadderBad; public static double ChkMin, ChkMinExp;
        static void SelfCheck(GameCtx g)
        {
            var r = g.Res; if (r == null || r.Pts == null) return; int np = r.NH + r.NA;
            for (int s = 0; s < r.N; s++)
            {
                int h = 0, a = 0;
                for (int i = 0; i < r.NH; i++) h += r.Pts[i][s];
                for (int i = r.NH; i < np; i++) a += r.Pts[i][s];
                ChkSims++; if (h != r.HomePts[s] || a != r.AwayPts[s]) ChkPtsBad++;
                ChkMinExp += 2 * (240 + 25 * r.OT[s]);
            }
            for (int i = 0; i < np; i++) ChkMin += r.MinSum[i];
            foreach (var p in Analysis.Players.Where(x => x.G == g))
                foreach (var st in Favorites.Stats)
                {
                    double prev = 2; var d = Favorites.DistOf(p, st);
                    foreach (int rung in Favorites.Ladder[st]) { double v = d.PAtLeast(rung); if (v > prev + 1e-12) ChkLadderBad++; prev = v; }
                }
        }
        public static string CheckLine()
        {
            return string.Format(U.IC, "  CHECK   simulated games {0:N0}: player points differ from the team score in {1:N0}; minutes per team-game {2:0.00} (expected {3:0.00}); ladder order violations {4}",
                ChkSims, ChkPtsBad, ChkSims > 0 ? ChkMin / (2.0 * ChkSims) : 0, ChkSims > 0 ? ChkMinExp / (2.0 * ChkSims) : 0, ChkLadderBad);
        }

        public static List<Pred> Run(DateTime from, DateTime to, int nsim, Action<string> log, bool sgp = false)
        {
            var all = new List<Pred>(); GameRecs = new List<GameRec>(); ChkSims = 0; ChkPtsBad = 0; ChkLadderBad = 0; ChkMin = 0; ChkMinExp = 0;
            lock (Program.BaseMargins) Program.BaseMargins.Clear();   // rebuilt date by date, so team form only sees earlier games
            Learner.Reset();                                          // trend learning also starts empty and only sees earlier dates
            TotalLearn.Reset();                                       // totals shift too
            for (var d = from.Date; d <= to.Date; d = d.AddDays(1))
            {
                Program.BuildSlate(d, false, true);
                if (Program.Games.Count == 0) continue;
                Program.Simulate(nsim, true, 8000);
                Analysis.Run(sgp);
                string ds = d.ToString("yyyy-MM-dd");
                var preds = Predictions.Collect(ds);
                var byId = Program.Games.ToDictionary(g => g.Def.EspnId, g => g.Info);
                Grader.Grade(preds, id => { GameData g; return id != null && byId.TryGetValue(id, out g) ? g : null; });
                Learner.Add(preds);
                TotalLearn.Add(preds);
                all.AddRange(preds);
                foreach (var g in Program.Games.Where(x => x.HasMarket))
                    GameRecs.Add(new GameRec
                    {
                        Date = ds, Game = g.Def.Away + "@" + g.Def.Home, MktMargin = -g.Def.DK.SprH, ModelMargin = g.ModelMeanMargin, MktNoVig = Program.NoVigHome(g.Def.DK), Blend = g.WinH,
                        HomeWon = g.Info.HomePts > g.Info.AwayPts ? 1 : 0, Margin = g.Info.HomePts - g.Info.AwayPts, Total = g.Info.HomePts + g.Info.AwayPts, MktTotal = g.Def.DK.Total,
                        ModelTotal = g.MeanTotal, PBlow = g.PBlowout
                    });
                foreach (var g in Program.Games) SelfCheck(g);
                log(string.Format(U.IC, "  {0}: {1} games simulated and graded", ds, Program.Games.Count));
            }
            return all;
        }

        // Fits extra minutes per unit of usage on the earlier 60% of dates, halves it (shrinkage), and adopts it only
        // if it lowers minutes error on the later 40%. Residuals are relative to the slope already in use.
        static string FitMinutesSlope(List<Pred> preds)
        {
            var S = Program.S;
            var rows = preds.Where(p => p.Kind == "MEAN" && p.Stat == "MIN" && !p.Void && !double.IsNaN(p.Actual) && p.Mean >= 12).ToList();
            var dates = rows.Select(r => r.Date).Distinct().OrderBy(d => d).ToList();
            if (dates.Count < 4 || rows.Count < 300) return "Minutes-usage slope: not enough games to fit; kept " + S.MinUsageSlope.ToString("0.0", U.IC) + ".";
            string cut = dates[(int)(dates.Count * 0.6)];
            var train = rows.Where(r => string.CompareOrdinal(r.Date, cut) < 0).ToList();
            var test = rows.Where(r => string.CompareOrdinal(r.Date, cut) >= 0).ToList();
            double mx = train.Average(r => r.Line - 0.45), my = train.Average(r => r.Actual - r.Mean);
            double sxy = train.Sum(r => (r.Line - 0.45 - mx) * (r.Actual - r.Mean - my)), sxx = train.Sum(r => (r.Line - 0.45 - mx) * (r.Line - 0.45 - mx));
            double resid = sxx > 0 ? sxy / sxx : 0;
            double delta = 0.5 * resid;
            Func<double, double> mse = dd => test.Average(r => { double a = r.Mean + dd * (r.Line - 0.45); return (r.Actual - a) * (r.Actual - a); });
            double before = mse(0), after = mse(delta);
            string note = string.Format(U.IC, "Minutes-usage slope: residual slope {0:0.0} on {1} player-games before {2}; half-strength change {3:+0.0;-0.0} tested on {4} later player-games: minutes MSE {5:0.00} -> {6:0.00}.", resid, train.Count, cut, delta, test.Count, before, after);
            if (after < before) { S.MinUsageSlope = Math.Round(S.MinUsageSlope + delta, 1); note += " Adopted: slope now " + S.MinUsageSlope.ToString("0.0", U.IC) + "."; }
            else note += " Not adopted: slope stays " + S.MinUsageSlope.ToString("0.0", U.IC) + ".";
            return note;
        }

        // Logit-linear map for double-double probabilities: fit on the earlier 60% of dates, keep only if it helps the rest.
        static string FitDdCalibration(List<Pred> preds)
        {
            var S = Program.S;
            var rows = preds.Where(p => p.Kind == "PLAYER" && p.Stat == "DD" && !p.Void && !double.IsNaN(p.Y) && !double.IsNaN(p.Mean)).ToList();
            var dates = rows.Select(r => r.Date).Distinct().OrderBy(d => d).ToList();
            if (dates.Count < 4 || rows.Count < 400) return "Double-double calibration: not enough games; kept current map.";
            string cut = dates[(int)(dates.Count * 0.6)];
            var train = rows.Where(r => string.CompareOrdinal(r.Date, cut) < 0).ToList(); var test = rows.Where(r => string.CompareOrdinal(r.Date, cut) >= 0).ToList();
            Func<double, double, double, double> map = (p, a, b) => { double q = Math.Min(0.999, Math.Max(0.001, p)); return 1 / (1 + Math.Exp(-(a + b * Math.Log(q / (1 - q))))); };
            double bestA = 0, bestB = 1, bestLl = double.MaxValue;
            // 2026-10-30: widened after the audit showed DD odds too squashed (25-40% calls hit ~20%, 55%+ calls hit ~80%)
            for (double a = -0.8; a <= 0.81; a += 0.1)
                for (double b = 0.6; b <= 1.81; b += 0.1)
                {
                    double ll = train.Sum(r => { double pp = map(r.Mean, a, b); return -(r.Y * Math.Log(pp) + (1 - r.Y) * Math.Log(1 - pp)); });
                    if (ll < bestLl) { bestLl = ll; bestA = a; bestB = b; }
                }
            double raw = test.Average(r => (r.Mean - r.Y) * (r.Mean - r.Y)), cur = test.Average(r => { double pp = map(r.Mean, S.DdLogitShift, S.DdLogitSlope); return (pp - r.Y) * (pp - r.Y); }), fit = test.Average(r => { double pp = map(r.Mean, bestA, bestB); return (pp - r.Y) * (pp - r.Y); });
            string note = string.Format(U.IC, "Double-double calibration: fitted shift {0:0.0}, slope {1:0.0} on {2} player-games; held-out Brier raw {3:0.00000}, current {4:0.00000}, fitted {5:0.00000}.", bestA, bestB, train.Count, raw, cur, fit);
            if (fit < cur) { S.DdLogitShift = Math.Round(bestA, 1); S.DdLogitSlope = Math.Round(bestB, 1); note += " Adopted."; } else note += " Kept current.";
            return note;
        }

        // Per-stat logit map for player thresholds (p -> logistic(a + b*logit p)), fitted on the earlier 60% of dates and kept only
        // for stats where it lowers Brier on the later 40%. The audit found 30-90% predictions running 2-3 pts high.
        public static string FitPropCalibration(List<Pred> preds)
        {
            var S = Program.S;
            var rows = preds.Where(p => p.Kind == "PLAYER" && !p.Void && !double.IsNaN(p.Y) && !double.IsNaN(p.P) && p.P > 0 && p.P < 1).ToList();
            var dates = rows.Select(r => r.Date).Distinct().OrderBy(d => d).ToList();
            if (dates.Count < 4) return "Prop calibration: not enough dates.";
            string cut = dates[(int)(dates.Count * 0.6)];
            var maps = new List<string>(); var notes = new List<string>();
            foreach (var st in new[] { "PTS", "REB", "AST", "3PM", "PRA" })
            {
                // the rows hold calibrated P if a map was in use; undo it so the refit starts from raw simulation shares
                var cur = Analysis.PropMap(st);
                Func<double, double> raw = p => Analysis.Uncal(p, cur.Item1, cur.Item2);
                var train = rows.Where(r => r.Stat == st && string.CompareOrdinal(r.Date, cut) < 0).ToList();
                var test = rows.Where(r => r.Stat == st && string.CompareOrdinal(r.Date, cut) >= 0).ToList();
                if (train.Count < 500 || test.Count < 300) continue;
                double bestA = 0, bestB = 1, bestLl = double.MaxValue;
                for (double a = -0.4; a <= 0.401; a += 0.05)
                    for (double b = 0.7; b <= 1.201; b += 0.05)
                    {
                        double ll = train.Sum(r => { double pp = Math.Min(0.999, Math.Max(0.001, Analysis.Cal(raw(r.P), a, b))); return -(r.Y * Math.Log(pp) + (1 - r.Y) * Math.Log(1 - pp)); });
                        if (ll < bestLl) { bestLl = ll; bestA = a; bestB = b; }
                    }
                double b0 = test.Average(r => { double p = raw(r.P); return (p - r.Y) * (p - r.Y); });
                double b1 = test.Average(r => { double p = Analysis.Cal(raw(r.P), bestA, bestB); return (p - r.Y) * (p - r.Y); });
                bool keep = b1 < b0 * 0.998;
                notes.Add(string.Format(U.IC, "{0}: shift {1:+0.00;-0.00} slope {2:0.00}, held-out Brier {3:0.00000} -> {4:0.00000}{5}", st, bestA, bestB, b0, b1, keep ? " adopted" : " not adopted"));
                if (keep) maps.Add(string.Format(U.IC, "{0}:{1:0.00}:{2:0.00}", st, bestA, bestB));
            }
            S.PropCal = string.Join(";", maps);
            return "Player-threshold calibration (fit before " + cut + ", tested after): " + string.Join("; ", notes) + ".";
        }

        // Brier by market on all dates and on the earlier / later halves (a change should help on both to be trusted)
        public static string Metrics(List<Pred> preds)
        {
            var dates = preds.Select(p => p.Date).Distinct().OrderBy(d => d).ToList();
            string cut = dates.Count > 1 ? dates[dates.Count / 2] : "";
            Func<IEnumerable<Pred>, string> br = xs => { var l = xs.Where(p => !p.Void && !double.IsNaN(p.Y) && !double.IsNaN(p.P)).ToList(); return l.Count == 0 ? "n/a" : l.Average(x => (x.P - x.Y) * (x.P - x.Y)).ToString("0.00000", U.IC); };
            var groups = new List<Tuple<string, Func<Pred, bool>>>
            {
                Tuple.Create("PROPS", (Func<Pred, bool>)(p => p.Kind == "PLAYER" && (p.Stat == "PTS" || p.Stat == "REB" || p.Stat == "AST" || p.Stat == "3PM" || p.Stat == "PRA"))),
                Tuple.Create("ML", (Func<Pred, bool>)(p => p.Kind == "ML")), Tuple.Create("SPREAD", (Func<Pred, bool>)(p => p.Kind == "SPREAD")), Tuple.Create("TOTAL", (Func<Pred, bool>)(p => p.Kind == "TOTAL")),
                Tuple.Create("TEAMQ3", (Func<Pred, bool>)(p => p.Kind == "TEAMQ3")), Tuple.Create("SGP", (Func<Pred, bool>)(p => p.Kind == "SGP")),
            };
            foreach (var st in new[] { "PTS", "REB", "AST", "3PM", "PRA", "DD", "Q3ALL", "FFG" }) { var s0 = st; groups.Add(Tuple.Create(st, (Func<Pred, bool>)(p => p.Kind == "PLAYER" && p.Stat == s0))); }
            string brier = string.Join("\n", groups.Select(g => string.Format(U.IC, "  {0,-7} all {1}  early {2}  late {3}", g.Item1, br(preds.Where(g.Item2)), br(preds.Where(p => g.Item2(p) && string.CompareOrdinal(p.Date, cut) < 0)), br(preds.Where(p => g.Item2(p) && string.CompareOrdinal(p.Date, cut) >= 0)))));
            return brier + "\n" + Scorecard(preds);
        }

        // Predefined scorecard for comparing a candidate setting with the baseline: three chronological periods. The last 20%
        // of dates is the untouched confirmation period (FINAL); the first 80% is split into EARLY and LATE halves.
        // Lower is better on every row except BLOWOUT, where predicted should match actual.
        public static string Scorecard(List<Pred> preds)
        {
            var dates = preds.Select(p => p.Date).Distinct().OrderBy(d => d, StringComparer.Ordinal).ToList(); if (dates.Count < 5) return "";
            string c2 = dates[(int)(dates.Count * 0.8)], c1 = dates[(int)(dates.Count * 0.4)];
            Func<string, int> seg = d => string.CompareOrdinal(d, c1) < 0 ? 0 : string.CompareOrdinal(d, c2) < 0 ? 1 : 2;
            var rows = new List<string>();
            Action<string, Func<int, double>, string> add = (name, f, fmt) => rows.Add(string.Format(U.IC, "  {0,-9} all {1}  early {2}  late {3}  final {4}", name, f(-1).ToString(fmt, U.IC), f(0).ToString(fmt, U.IC), f(1).ToString(fmt, U.IC), f(2).ToString(fmt, U.IC)));
            Func<Func<Pred, bool>, Func<int, double>> brier = sel => s => { var l = preds.Where(p => sel(p) && !p.Void && !double.IsNaN(p.Y) && !double.IsNaN(p.P) && (s < 0 || seg(p.Date) == s)).ToList(); return l.Count == 0 ? double.NaN : l.Average(x => (x.P - x.Y) * (x.P - x.Y)); };
            Func<string, Func<int, double>> mae = st => s => { var l = preds.Where(p => p.Kind == "MEAN" && p.Stat == st && !string.IsNullOrEmpty(p.Pid) && !p.Void && !double.IsNaN(p.Actual) && (s < 0 || seg(p.Date) == s)).ToList(); return l.Count == 0 ? double.NaN : l.Average(x => Math.Abs(x.Mean - x.Actual)); };
            add("S_WIN", brier(p => p.Kind == "ML"), "0.00000");
            add("S_LADDER", brier(p => p.Kind == "PLAYER" && (p.Stat == "PTS" || p.Stat == "REB" || p.Stat == "AST" || p.Stat == "3PM")), "0.00000");
            add("S_FAV", brier(p => p.Kind == "FAV"), "0.00000");
            add("S_MIN", mae("MIN"), "0.000"); add("S_PTS", mae("PTS"), "0.000"); add("S_REB", mae("REB"), "0.000"); add("S_AST", mae("AST"), "0.000"); add("S_3PM", mae("3PM"), "0.000");
            // per-minute scoring error: points per 36 projected vs actual, players who logged 10+ minutes (separates rate misses from minutes misses)
            var pm = preds.Where(p => p.Kind == "MEAN" && (p.Stat == "MIN" || p.Stat == "PTS") && !string.IsNullOrEmpty(p.Pid) && !p.Void && !double.IsNaN(p.Actual)).GroupBy(p => p.Date + "|" + p.Pid)
                .Select(gr => new { D = gr.First().Date, M = gr.FirstOrDefault(x => x.Stat == "MIN"), P = gr.FirstOrDefault(x => x.Stat == "PTS") }).Where(x => x.M != null && x.P != null && x.M.Actual >= 10 && x.M.Mean >= 10).ToList();
            add("S_PTS36", s => { var l = pm.Where(x => s < 0 || seg(x.D) == s).ToList(); return l.Count == 0 ? double.NaN : l.Average(x => Math.Abs(36 * x.P.Actual / x.M.Actual - 36 * x.P.Mean / x.M.Mean)); }, "0.000");
            var gr2 = GameRecs;
            Func<Func<GameRec, double>, Func<int, double>> gavg = f => s => { var l = gr2.Where(r => s < 0 || seg(r.Date) == s).ToList(); return l.Count == 0 ? double.NaN : l.Average(f); };
            add("S_MARGIN", gavg(r => Math.Abs(r.Margin - r.ModelMargin)), "0.00"); add("S_TOTAL", gavg(r => Math.Abs(r.Total - r.ModelTotal)), "0.00");
            add("S_BLOWP", gavg(r => r.PBlow), "0.000"); add("S_BLOWA", gavg(r => Math.Abs(r.Margin) >= 20 ? 1.0 : 0.0), "0.000");
            add("S_GAMES", s => gr2.Count(r => s < 0 || seg(r.Date) == s), "0");
            return string.Join("\n", rows) + "\n" + CheckLine() + string.Format(U.IC, "\n  PERIODS early before {0}, late before {1}, final from {1}", c1, c2);
        }

        public static string Validate(Action<string> log, string outName = "backtest_latest.csv")
        {
            var S = Program.S;
            var preds = Run(S.SeasonStart, DateTime.Now.Date.AddDays(-1), S.BacktestSims, log, true);
            Pred.Save(Program.P(@"ledger\" + outName), preds);
            if (outName == "backtest_latest.csv") Program.SaveBaseMargins();   // live team form reads these walk-forward margins
            log("Brier by market (all / earlier half / later half of dates):\n" + Metrics(preds));
            var hi = preds.Where(p => p.Kind == "MEAN" && !p.Void && !double.IsNaN(p.Actual) && p.Line >= 0.62).ToList();
            string s = string.Format(U.IC, "Validation backtest with current settings: player-prop Brier {0:0.00000}; high-usage minutes bias {1:+0.00;-0.00}, points bias {2:+0.00;-0.00}",
                PropBrier(preds), hi.Where(p => p.Stat == "MIN").Average(p => p.Actual - p.Mean), hi.Where(p => p.Stat == "PTS").Average(p => p.Actual - p.Mean));
            var rel = Grader.Reliability(preds.Where(p => p.Kind == "PLAYER"));
            s += "\nBy stat: " + string.Join("; ", new[] { "PTS", "REB", "AST", "3PM", "PRA", "DD" }.Select(st =>
            {
                var l = preds.Where(p => p.Kind == "PLAYER" && p.Stat == st && !p.Void && !double.IsNaN(p.Y)).ToList();
                return l.Count == 0 ? st + " n/a" : string.Format(U.IC, "{0} {1:0.00000} (pred {2:0.000} obs {3:0.000})", st, l.Average(x => (x.P - x.Y) * (x.P - x.Y)), l.Average(x => x.P), l.Average(x => x.Y));
            }));
            s += "\nReliability: " + string.Join("; ", rel.Where(b => b[2] > 0).Select(b => string.Format(U.IC, "{0:0.0}-{1:0.0}: {2:0.000}->{3:0.000}", b[0], b[1], b[3], b[4])));
            log(s);
            return s;
        }

        static double PropBrier(List<Pred> preds)
        {
            var l = preds.Where(p => p.Kind == "PLAYER" && !p.Void && !double.IsNaN(p.Y) && (p.Stat == "PTS" || p.Stat == "REB" || p.Stat == "AST" || p.Stat == "3PM" || p.Stat == "PRA")).ToList();
            return l.Count == 0 ? double.NaN : l.Average(x => (x.P - x.Y) * (x.P - x.Y));
        }

        public static string Recalibrate(Action<string> log)
        {
            var S = Program.S;
            DateTime from = S.SeasonStart, to = DateTime.Now.Date.AddDays(-1);
            double keepP = S.SigmaPlayer, keepM = S.SigmaMin;
            // Time budget (2026-12-19): a full recalibration is 22 passes over the season, so it grows with every game and the cloud
            // job was cut off with nothing saved. Three passes are always needed; the other 19 each test one alternative. When they no
            // longer fit in RecalBudgetMin, each alternative is tested every second (third, ...) day instead, and nothing new is
            // started that would run past the budget. A setting whose test is skipped keeps its current value.
            const int OptionalPasses = 19, NeededPasses = 3;
            var clock = System.Diagnostics.Stopwatch.StartNew(); double longest = 0; int turn = 0, every = 0, day = (int)(DateTime.Now.Date - S.SeasonStart).TotalDays;
            var skipped = new List<string>();
            Func<List<Pred>> pass = () => { double t0 = clock.Elapsed.TotalMinutes; var r = Run(from, to, S.BacktestSims, log); longest = Math.Max(longest, clock.Elapsed.TotalMinutes - t0); return r; };
            Func<bool> late = () => S.RecalBudgetMin > 0 && clock.Elapsed.TotalMinutes + longest > S.RecalBudgetMin;
            Func<string, bool> notToday = what =>
            {
                int mine = turn++;
                if (S.RecalBudgetMin <= 0) return false;
                if (every == 0) every = Math.Max(1, (int)Math.Ceiling(OptionalPasses * longest / Math.Max(longest, S.RecalBudgetMin - NeededPasses * longest)));
                if ((mine + day) % every == 0 && !late()) return false;
                skipped.Add(what); return true;
            };
            var grid = new List<Tuple<double, double, double, List<Pred>, List<GameRec>>>();
            // 2026-10-29 audit: SD 0.18 never won and 0.20 sat on the grid edge, so the grid moved up
            // the current pair runs first, so there is always a result to keep and a measured pass to plan the rest with
            foreach (var pair in new[] { 0.0, 0.10 }.SelectMany(a => new[] { 0.20, 0.28, 0.36 }.Select(b2 => Tuple.Create(a, b2))).OrderBy(x => Math.Abs(x.Item1 - keepP) < 1e-9 && Math.Abs(x.Item2 - keepM) < 1e-9 ? 0 : 1).ToList())
                {
                    double sp = pair.Item1, sm = pair.Item2;
                    if (grid.Count > 0 && notToday(string.Format(U.IC, "shooting-night SD {0:0.00} with minutes SD {1:0.00}", sp, sm))) continue;
                    S.SigmaPlayer = sp; S.SigmaMin = sm;
                    log(string.Format(U.IC, "Backtest with player shooting-night SD {0:0.00}, minutes SD {1:0.00} ...", sp, sm));
                    var preds = pass();
                    double b = PropBrier(preds);
                    log(string.Format(U.IC, "  -> player-prop Brier {0:0.00000}", b));
                    grid.Add(Tuple.Create(sp, sm, b, preds, GameRecs));
                }
            var best = grid.OrderBy(x => x.Item3).First();
            var baseline = grid.FirstOrDefault(x => Math.Abs(x.Item1 - keepP) < 1e-9 && Math.Abs(x.Item2 - keepM) < 1e-9) ?? best;
            S.SigmaPlayer = best.Item1; S.SigmaMin = best.Item2;
            var preds0 = best.Item4; var recs = best.Item5;

            // market weight check (normal approximation around the two mean margins)
            double sd = Program.HistStats.ContainsKey("margin_resid_sd") ? Program.HistStats["margin_resid_sd"] : 14;
            var wRes = new List<Tuple<double, double, double>>();
            foreach (double w in new[] { 0.0, 0.25, 0.5, 0.75, 0.9, 1.0 })
            {
                double ll = 0, br = 0;
                foreach (var r in recs)
                {
                    double p = Report.Phi((w * r.MktMargin + (1 - w) * r.ModelMargin) / sd);
                    p = Math.Min(0.999, Math.Max(0.001, p));
                    ll += -(r.HomeWon * Math.Log(p) + (1 - r.HomeWon) * Math.Log(1 - p)); br += (p - r.HomeWon) * (p - r.HomeWon);
                }
                wRes.Add(Tuple.Create(w, ll / Math.Max(1, recs.Count), br / Math.Max(1, recs.Count)));
            }
            // the owner runs the model as its own predictor (2026-10-31): the market weight is reported here, never moved automatically
            bool moveW = false;

            string slopeNote = FitMinutesSlope(preds0);
            // opponent defensive profiles: only switched on (or strengthened) when they improve out-of-sample prop accuracy
            double keepMs = S.MatchupStrength, bestMs = keepMs, bestMsB = best.Item3;
            var msNotes = new List<string>();
            foreach (double ms in new[] { 0.0, 0.5, 1.0 })
            {
                if (Math.Abs(ms - keepMs) < 1e-9) { msNotes.Add(string.Format(U.IC, "{0:0.0}: {1:0.00000} (current)", ms, best.Item3)); continue; }
                if (notToday(string.Format(U.IC, "matchup strength {0:0.0}", ms))) continue;
                S.MatchupStrength = ms;
                log(string.Format(U.IC, "Backtest with matchup strength {0:0.0} ...", ms));
                double b = PropBrier(pass());
                msNotes.Add(string.Format(U.IC, "{0:0.0}: {1:0.00000}", ms, b));
                if (b < bestMsB * 0.998) { bestMsB = b; bestMs = ms; }
            }
            S.MatchupStrength = bestMs;
            // hot-start weighting (scoring inputs lean harder on this season for players outscoring last season):
            // adopted only when it lowers prop Brier on both the earlier and the later half of the dates
            {
                Func<List<Pred>, Tuple<double, double>> halves = ps =>
                {
                    var l = ps.Where(p => p.Kind == "PLAYER" && !p.Void && !double.IsNaN(p.Y) && (p.Stat == "PTS" || p.Stat == "REB" || p.Stat == "AST" || p.Stat == "3PM" || p.Stat == "PRA")).ToList();
                    var ds = l.Select(p => p.Date).Distinct().OrderBy(d => d).ToList(); string cut = ds[ds.Count / 2];
                    Func<IEnumerable<Pred>, double> b = xs => xs.Average(x => (x.P - x.Y) * (x.P - x.Y));
                    return Tuple.Create(b(l.Where(p => string.CompareOrdinal(p.Date, cut) < 0)), b(l.Where(p => string.CompareOrdinal(p.Date, cut) >= 0)));
                };
                // season-trend switches from the data bank: each alternative must beat the current setting on both halves
                bool roomForSwitches = !late(); if (!roomForSwitches) skipped.Add("every season-trend switch");
                var cur = roomForSwitches ? halves(pass()) : Tuple.Create(double.NaN, double.NaN);
                if (roomForSwitches) foreach (var alt in new[] { Tuple.Create("HotStartWeight", S.HotStartWeight > 1 ? 1.0 : 3.0), Tuple.Create("MinRecency", S.MinRecency > 0 ? 0.0 : 0.25),
                    Tuple.Create("RatePriorMin", S.RatePriorMin > 150 ? 150.0 : 300.0), Tuple.Create("GammaOverride", S.GammaOverride > 0 ? 0.0 : 1.0),
                    // trend learning (2026-11-12): last-3-game minutes, and scoring / assist rates learned from the model's own misses
                    Tuple.Create("MinTrend", S.MinTrend > 0 ? 0.0 : 0.25), Tuple.Create("LearnPtsK", S.LearnPtsK > 0 ? 0.0 : 300.0), Tuple.Create("LearnAstK", S.LearnAstK > 0 ? 0.0 : 50.0),
                    // per-player spread (2026-11-14): lost on every period with 10-13 games per player; retested daily as samples grow
                    Tuple.Create("SpreadK", S.SpreadK > 0 ? 0.0 : 15.0) })
                {
                    if (notToday(alt.Item1 + " = " + alt.Item2.ToString(U.IC))) continue;
                    var fld = typeof(Settings).GetField(alt.Item1); double keepV = (double)fld.GetValue(S);
                    fld.SetValue(S, alt.Item2);
                    log(string.Format(U.IC, "Backtest with {0} = {1} ...", alt.Item1, alt.Item2));
                    var res = halves(pass());
                    bool sw = res.Item1 < cur.Item1 && res.Item2 < cur.Item2;
                    var before = cur;   // printed below as the old score (it used to print the new score twice after a switch)
                    if (sw) cur = res; else fld.SetValue(S, keepV);
                    slopeNote += string.Format(U.IC, "\n{0} {1} vs {2}: prop Brier earlier half {3:0.000000} vs {4:0.000000}, later half {5:0.000000} vs {6:0.000000}. Using {7}.", alt.Item1, keepV, alt.Item2, before.Item1, res.Item1, before.Item2, res.Item2, fld.GetValue(S));
                }

                // team form vs the model's own pre-game margins (how far each team has beaten what the model expected so far):
                // judged on moneyline Brier, which it targets, and adopted only if that improves on both halves without hurting
                // player props. The owner runs the model without market inputs (2026-10-31), so only the model-based form is tested.
                S.TeamFormSource = "model";
                if (late()) skipped.Add("team form, recent form and the totals shift");
                else {
                Func<List<Pred>, Tuple<double, double>> mlHalves = ps =>
                {
                    var l = ps.Where(p => p.Kind == "ML" && !p.Void && !double.IsNaN(p.Y) && !double.IsNaN(p.P)).ToList();
                    var ds = l.Select(p => p.Date).Distinct().OrderBy(x => x).ToList(); string cut = ds[ds.Count / 2];
                    Func<IEnumerable<Pred>, double> b = xs => xs.Average(x => (x.P - x.Y) * (x.P - x.Y));
                    return Tuple.Create(b(l.Where(p => string.CompareOrdinal(p.Date, cut) < 0)), b(l.Where(p => string.CompareOrdinal(p.Date, cut) >= 0)));
                };
                double keepW = S.TeamFormWeight, bestW = keepW;
                var basePreds = pass();
                var baseMl = mlHalves(basePreds); var baseProp = halves(basePreds); var bestMl = baseMl; var bestPreds = basePreds;
                var formNotes = new List<string> { string.Format(U.IC, "{0}: {1:0.00000} / {2:0.00000}", keepW, baseMl.Item1, baseMl.Item2) };
                foreach (double w in new[] { 0.0, 0.5, 1.0 })
                {
                    if (Math.Abs(w - keepW) < 1e-9) continue;
                    if (notToday(string.Format(U.IC, "team-form weight {0}", w))) continue;
                    S.TeamFormWeight = w;
                    log(string.Format(U.IC, "Backtest with team-form weight {0} ...", w));
                    var ps = pass(); var ml = mlHalves(ps); var pr = halves(ps);
                    formNotes.Add(string.Format(U.IC, "{0}: {1:0.00000} / {2:0.00000} (props {3:0.00000} / {4:0.00000})", w, ml.Item1, ml.Item2, pr.Item1, pr.Item2));
                    if (ml.Item1 < bestMl.Item1 && ml.Item2 < bestMl.Item2 && pr.Item1 <= baseProp.Item1 + 0.0002 && pr.Item2 <= baseProp.Item2 + 0.0002) { bestW = w; bestMl = ml; bestPreds = ps; }
                }
                S.TeamFormWeight = bestW;
                slopeNote += "\nTeam form vs the model's own margins, moneyline Brier earlier / later half: " + string.Join("; ", formNotes) + string.Format(U.IC, ". Using {0}.", bestW);
                // recent form (2026-11-28, the user asked for trends to count): the same surprise with the latest games weighted most,
                // on top of season form. Offline it helped the later half only (0.19483 vs 0.19563, earlier 0.18444 vs 0.18334), so it
                // starts off; adopted only if moneyline Brier improves on both halves without hurting player props
                {
                    double keepR = S.RecentFormWeight, altR = keepR > 0 ? 0 : 0.2;
                    if (!notToday(string.Format(U.IC, "recent-form weight {0}", altR)))
                    {
                    var refMl = bestMl; var refProp = halves(bestPreds);
                    S.RecentFormWeight = altR;
                    log(string.Format(U.IC, "Backtest with recent-form weight {0} ...", altR));
                    var rps = pass(); var rml = mlHalves(rps); var rpr = halves(rps);
                    bool useR = rml.Item1 < refMl.Item1 && rml.Item2 < refMl.Item2 && rpr.Item1 <= refProp.Item1 + 0.0002 && rpr.Item2 <= refProp.Item2 + 0.0002;
                    if (!useR) S.RecentFormWeight = keepR;
                    slopeNote += string.Format(U.IC, "\nRecent form (half-life {0} games) {1} vs {2}: moneyline Brier earlier half {3:0.00000} vs {4:0.00000}, later half {5:0.00000} vs {6:0.00000}. Using {7}.",
                        S.RecentFormHalfLife, keepR, altR, refMl.Item1, rml.Item1, refMl.Item2, rml.Item2, S.RecentFormWeight);
                    }
                }
                // totals learning (2026-11-27): judged on over/under Brier; the alternative must win on both halves of the dates
                Func<List<Pred>, Tuple<double, double>> totHalves = ps =>
                {
                    var l = ps.Where(p => p.Kind == "TOTAL" && p.Stat == "OVER" && !p.Void && !double.IsNaN(p.Y) && !double.IsNaN(p.P)).ToList();
                    var ds = l.Select(p => p.Date).Distinct().OrderBy(x => x).ToList(); if (ds.Count < 4) return Tuple.Create(double.NaN, double.NaN);
                    string cut = ds[ds.Count / 2];
                    Func<IEnumerable<Pred>, double> b = xs => xs.Average(x => (x.P - x.Y) * (x.P - x.Y));
                    return Tuple.Create(b(l.Where(p => string.CompareOrdinal(p.Date, cut) < 0)), b(l.Where(p => string.CompareOrdinal(p.Date, cut) >= 0)));
                };
                double keepT = S.TotalLearnK, altT = keepT > 0 ? 0 : 20;
                var baseT = totHalves(basePreds);
                if (!notToday(string.Format(U.IC, "TotalLearnK = {0}", altT)))
                {
                S.TotalLearnK = altT;
                log(string.Format(U.IC, "Backtest with TotalLearnK = {0} ...", altT));
                var altTot = totHalves(pass());
                if (!(altTot.Item1 < baseT.Item1 && altTot.Item2 < baseT.Item2)) S.TotalLearnK = keepT;
                slopeNote += string.Format(U.IC, "\nTotalLearnK {0} vs {1}: over/under Brier earlier half {2:0.00000} vs {3:0.00000}, later half {4:0.00000} vs {5:0.00000}. Using {6}.", keepT, altT, baseT.Item1, altTot.Item1, baseT.Item2, altTot.Item2, S.TotalLearnK);
                }
                }
            }
            slopeNote += string.Format(U.IC, "\nTime: {0:0} of {1:0} minutes, longest pass {2:0.0}.", clock.Elapsed.TotalMinutes, S.RecalBudgetMin, longest)
                + (skipped.Count == 0 ? " Every alternative was tested." : string.Format(U.IC, " Not tested today to stay inside the budget (each alternative gets a turn every {0} days; current values kept): {1}.", Math.Max(1, every), string.Join("; ", skipped)));
            slopeNote += "\n" + FitDdCalibration(preds0);
            slopeNote += "\n" + FitPropCalibration(preds0);
            slopeNote += "\nMatchup strength (player-prop Brier): " + string.Join("; ", msNotes) + string.Format(U.IC, ". Using {0:0.0}.", bestMs);
            S.LastRecalibration = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + string.Format(U.IC, " on {0} games ({1} to {2})", recs.Count, from.ToString("MMM d", U.IC), to.ToString("MMM d", U.IC));
            S.Save(Program.P("settings.ini"));
            Pred.Save(Program.P(@"ledger\backtest_latest.csv"), preds0);

            var sb = new StringBuilder();
            sb.AppendLine(string.Format(U.IC, "Walk-forward backtest {0:yyyy-MM-dd} to {1:yyyy-MM-dd}: {2} games, {3:N0} sims per game. Player data, minutes and rates use only games before each date; availability uses who actually dressed; market = DraftKings closing line (ESPN).", from, to, recs.Count, S.BacktestSims));
            foreach (var x in grid.OrderBy(x => x.Item1).ThenBy(x => x.Item2)) sb.AppendLine(string.Format(U.IC, "  player shooting-night SD {0:0.00}, minutes SD {1:0.00}: player-prop Brier {2:0.00000}{3}", x.Item1, x.Item2, x.Item3, x == best ? "  <- selected" : ""));
            sb.AppendLine(string.Format(U.IC, "Selected vs previous setting: Brier {0:0.00000} vs {1:0.00000} ({2:+0.0%;-0.0%} change).", best.Item3, baseline.Item3, (best.Item3 - baseline.Item3) / baseline.Item3));
            if (recs.Count > 0)
            {
                double bBlend = recs.Average(r => (r.Blend - r.HomeWon) * (r.Blend - r.HomeWon));
                var withMl = recs.Where(r => !double.IsNaN(r.MktNoVig)).ToList();
                sb.AppendLine(string.Format(U.IC, "Moneyline Brier: simulation {0:0.0000}; DraftKings closing no-vig {1:0.0000} (n={2}). Mean margin error: market {3:0.0}, model-only {4:0.0} pts. Mean total error vs closing total {5:+0.0;-0.0} pts.",
                    bBlend, withMl.Count > 0 ? withMl.Average(r => (r.MktNoVig - r.HomeWon) * (r.MktNoVig - r.HomeWon)) : double.NaN, withMl.Count,
                    recs.Average(r => Math.Abs(r.Margin - r.MktMargin)), recs.Average(r => Math.Abs(r.Margin - r.ModelMargin)), recs.Average(r => r.Total - r.MktTotal)));
                sb.AppendLine("Market weight check (log loss, normal approximation): " + string.Join("; ", wRes.Select(x => string.Format(U.IC, "w={0:0.00}: {1:0.0000}", x.Item1, x.Item2))) + (moveW ? string.Format(U.IC, ". Market weight moved to {0:0.00}.", S.MarketWeight) : string.Format(U.IC, ". Market weight stays {0:0.00}: the model runs on its own numbers and DraftKings is only a comparison.", S.MarketWeight)));
            }
            foreach (var st in new[] { "PTS", "REB", "AST", "3PM", "MIN" })
            {
                var l = preds0.Where(p => p.Kind == "MEAN" && p.Stat == st && !p.Void && !double.IsNaN(p.Actual)).ToList(); if (l.Count == 0) continue;
                var hi = l.Where(p => p.Line >= 0.62).ToList();
                sb.AppendLine(string.Format(U.IC, "Projected {0}: mean {1:0.00} vs actual {2:0.00} (bias {3:+0.00;-0.00}, MAE {4:0.00}, n={5}){6}", st, l.Average(x => x.Mean), l.Average(x => x.Actual), l.Average(x => x.Mean - x.Actual), l.Average(x => Math.Abs(x.Mean - x.Actual)), l.Count,
                    hi.Count >= 20 ? string.Format(U.IC, "; high-usage players bias {0:+0.00;-0.00} (n={1})", hi.Average(x => x.Mean - x.Actual), hi.Count) : ""));
            }
            sb.AppendLine(slopeNote);
            var rel = Grader.Reliability(preds0.Where(p => p.Kind == "PLAYER"));
            sb.AppendLine("Player-threshold reliability (predicted -> observed): " + string.Join("; ", rel.Where(b => b[2] > 0).Select(b => string.Format(U.IC, "{0:0.00}-{1:0.00}: {2:0.000}->{3:0.000} (n={4})", b[0], b[1], b[3], b[4], b[2]))));
            File.WriteAllText(Program.P(@"ledger\recalibration.txt"), sb.ToString());
            log(sb.ToString());
            return sb.ToString();
        }
    }
}
