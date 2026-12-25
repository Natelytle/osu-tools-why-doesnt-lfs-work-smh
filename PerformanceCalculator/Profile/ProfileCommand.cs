// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using Parquet;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alba.CsConsoleFormat;
using JetBrains.Annotations;
using McMaster.Extensions.CommandLineUtils;
using Newtonsoft.Json;
using osu.Game.Online.API.Requests.Responses;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Scoring;
using osu.Game.Scoring;

namespace PerformanceCalculator.Profile
{
    [Command(Name = "profile", Description = "Computes the total performance (pp) of a profile.")]
    public class ProfileCommand : ApiCommand
    {
        [UsedImplicitly]
        [Argument(0, Name = "user", Description = "User ID is preferred, but username should also work.")]
        public string ProfileName { get; } = null!;

        [UsedImplicitly]
        [Option(Template = "-r|--ruleset:<ruleset-id>", Description = "The ruleset to compute the profile for.\n"
                                                                      + "Values: 0 - osu!, 1 - osu!taiko, 2 - osu!catch, 3 - osu!mania")]
        [AllowedValues("0", "1", "2", "3")]
        public int? Ruleset { get; }

        [UsedImplicitly]
        [Option(Template = "--new-weights", Description = "Also compute a soft-dedup total (BoBERT similarity) in addition to the plain local total, reading embeddings.parquet directly. Override the location with --embeddings or the BOBERT_RUN_DIR environment variable.")]
        public bool NewWeights { get; }

        [UsedImplicitly]
        [Option(Template = "--power:<power>", Description = "Similarity exponent for --new-weights (default: 10).")]
        public double NewWeightsPower { get; } = 10.0;

        private const int max_api_scores = 200;
        private const int max_api_scores_in_one_query = 100;

        public override void Execute()
        {
            var displayPlays = new List<UserPlayInfo>();

            var ruleset = LegacyHelper.GetRulesetFromLegacyID(Ruleset ?? 0);
            string rulesetApiName = LegacyHelper.GetRulesetShortNameFromId(Ruleset ?? 0);

            Console.WriteLine("Getting user data...");
            var userData = GetJsonFromApi<APIUser>($"users/{ProfileName}/{ruleset.ShortName}");

            Console.WriteLine("Getting user top scores...");

            var apiScores = new List<SoloScoreInfo>();

            for (int i = 0; i < max_api_scores; i += max_api_scores_in_one_query)
            {
                apiScores.AddRange(GetJsonFromApi<List<SoloScoreInfo>>($"users/{userData.Id}/scores/best?mode={rulesetApiName}&limit={max_api_scores_in_one_query}&offset={i}"));
                Thread.Sleep(200);
            }

            foreach (var play in apiScores)
            {
                var working = ProcessorWorkingBeatmap.FromFileOrId(play.BeatmapID.ToString());

                Mod[] mods = play.Mods.Select(x => x.ToMod(ruleset)).ToArray();

                var scoreInfo = play.ToScoreInfo(mods, working.BeatmapInfo);
                scoreInfo.Ruleset = ruleset.RulesetInfo;

                var difficultyCalculator = ruleset.CreateDifficultyCalculator(working);
                var difficultyAttributes = difficultyCalculator.Calculate(scoreInfo.Mods);
                var performanceCalculator = ruleset.CreatePerformanceCalculator();

                var ppAttributes = performanceCalculator?.Calculate(scoreInfo, difficultyAttributes);
                var thisPlay = new UserPlayInfo
                {
                    Beatmap = working.BeatmapInfo,
                    LocalPP = ppAttributes?.Total ?? 0,
                    LivePP = play.PP ?? 0.0,
                    Mods = scoreInfo.Mods.Select(m => m.Acronym).ToArray(),
                    MissCount = play.Statistics.GetValueOrDefault(HitResult.Miss),
                    Accuracy = scoreInfo.Accuracy * 100,
                    Combo = play.MaxCombo,
                    MaxCombo = difficultyAttributes.MaxCombo
                };

                displayPlays.Add(thisPlay);
            }

            var localOrdered = displayPlays.OrderByDescending(p => p.LocalPP).ToList();
            var liveOrdered = displayPlays.OrderByDescending(p => p.LivePP).ToList();

            int index = 0;
            double totalLocalPP = localOrdered.Sum(play => Math.Pow(0.95, index++) * play.LocalPP);
            double totalLivePP = (double)(userData.Statistics.PP ?? 0);

            // https://github.com/ppy/osu-queue-score-statistics/blob/842653412d66eef527f7b7067b7cf50e886de954/osu.Server.Queues.ScoreStatisticsProcessor/Helpers/UserTotalPerformanceAggregateHelper.cs#L36-L38
            // this might be slightly incorrect for some profiles due to the deduplication happening on the osu-queue-score-statistics side which we can't account for here
            double playcountBonusPP = (417.0 - 1.0 / 3.0) * (1.0 - Math.Pow(0.995, Math.Min(userData.BeatmapPlayCountsCount, 1000)));
            totalLocalPP += playcountBonusPP;

            double totalDiffPP = totalLocalPP - totalLivePP;

            // Live-formula baseline (best pp per beatmap_id, 0.95^rank, no
            // playcount bonus), plus the soft-dedup variant when embeddings
            // are supplied. See SoftDedupTotal.
            double liveWeightingPP = liveWeightingTotal(displayPlays);
            double? newWeightingPP = null;
            List<(UserPlayInfo Play, double DiscountedPp, double Contribution)>? newWeightsPicks = null;

            if (NewWeights)
            {
                string mode = modeName(Ruleset ?? 0);
                const string embeddings_dir = "Embeddings/";

                string embeddingsPath = AppContext.BaseDirectory + embeddings_dir + mode + "_embeddings.parquet";

                if (!File.Exists(embeddingsPath))
                    throw new FileNotFoundException($"Embeddings could not be found at {embeddingsPath}");

                Console.WriteLine($"Loading BoBERT embeddings from {embeddingsPath}...");
                var embeddings = createMapEmbeddingsAsync(embeddingsPath).GetAwaiter().GetResult();
                newWeightingPP = newWeightingTotal(displayPlays, embeddings, NewWeightsPower, out newWeightsPicks);
            }

            var pickInfo = new Dictionary<UserPlayInfo, (double TotalNerf, double EffectivePP)>();

            if (newWeightsPicks != null)
            {
                foreach (var pick in newWeightsPicks)
                    pickInfo[pick.Play] = (pick.Play.LocalPP > 0 ? pick.DiscountedPp / pick.Play.LocalPP : 1.0, pick.DiscountedPp);
            }

            var displayOrder = newWeightsPicks != null
                ? newWeightsPicks.Select(p => p.Play).ToList()
                : localOrdered;

            if (OutputJson)
            {
                string json = JsonConvert.SerializeObject(new
                {
                    userData.Username,
                    LivePp = totalLivePP,
                    LocalPp = totalLocalPP,
                    PlaycountPp = playcountBonusPP,
                    HardDedupPp = liveWeightingPP,
                    NewWeightsPp = newWeightingPP,
                    NewWeightsPicks = newWeightsPicks?.Select((pick, rank) => new
                    {
                        Rank = rank,
                        BeatmapId = pick.Play.Beatmap.OnlineID,
                        DiscountedPp = pick.DiscountedPp,
                        Contribution = pick.Contribution
                    }),
                    Scores = displayOrder.Select(item => new
                    {
                        BeatmapId = item.Beatmap.OnlineID,
                        BeatmapName = item.Beatmap.ToString(),
                        item.Combo,
                        item.Accuracy,
                        item.MissCount,
                        item.Mods,
                        LivePp = item.LivePP,
                        LocalPp = item.LocalPP,
                        SimilarityNerf = pickInfo.TryGetValue(item, out var pi) ? pi.TotalNerf : (double?)null,
                        EffectivePp = pickInfo.TryGetValue(item, out var pj) ? pj.EffectivePP : (double?)null,
                        PositionChange = liveOrdered.IndexOf(item) - displayOrder.IndexOf(item)
                    })
                });

                Console.Write(json);
            }
            else
            {
                OutputDocument(new Document(
                    new Span($"User:     {userData.Username}"), "\n",
                    new Span($"Live PP:  {totalLivePP:F1} (including {playcountBonusPP:F1}pp from playcount)"), "\n",
                    new Span($"Local PP: {totalLocalPP:F1} ({totalDiffPP:+0.0;-0.0;-})"), "\n",
                    new Span($"Live Weighting PP: {liveWeightingPP:F1}"), "\n",
                    new Span(newWeightingPP.HasValue
                        ? $"New Weighting PP: {newWeightingPP.Value:F1} (power {NewWeightsPower})"
                        : "New Weighting PP: not computed (pass --new-weights)"), "\n",
                    new Grid
                    {
                        Columns =
                        {
                            GridLength.Char(4), GridLength.Char(120), GridLength.Char(12), GridLength.Char(10), GridLength.Char(8),
                            GridLength.Char(16), GridLength.Char(9), GridLength.Char(10), GridLength.Char(10), GridLength.Char(14),
                            GridLength.Char(11), GridLength.Char(17)
                        },
                        Children =
                        {
                            new Cell("#"),
                            new Cell("beatmap"),
                            new Cell("max combo"),
                            new Cell("accuracy"),
                            new Cell("misses"),
                            new Cell("mods"),
                            new Cell("live pp"),
                            new Cell("local pp"),
                            new Cell("dedupe \u00d7"),
                            new Cell("effective pp"),
                            new Cell("pp change"),
                            new Cell("position change"),
                            displayOrder.Select(item => new[]
                            {
                                new Cell($"{displayOrder.IndexOf(item) + 1}"),
                                new Cell($"{item.Beatmap.OnlineID} - {item.Beatmap}"),
                                new Cell($"{item.Combo}/{item.MaxCombo}x") { Align = Align.Right },
                                new Cell($"{Math.Round(item.Accuracy, 2)}%") { Align = Align.Right },
                                new Cell($"{item.MissCount}") { Align = Align.Right },
                                new Cell($"{(item.Mods.Length > 0 ? string.Join(", ", item.Mods) : "None")}") { Align = Align.Right },
                                new Cell($"{item.LivePP:F1}") { Align = Align.Right },
                                new Cell($"{item.LocalPP:F1}") { Align = Align.Right },
                                new Cell(pickInfo.TryGetValue(item, out var pi) ? $"{pi.TotalNerf:F3}" : "\u2014") { Align = Align.Right },
                                new Cell(pickInfo.TryGetValue(item, out var pj) ? $"{pj.EffectivePP:F1}" : "\u2014") { Align = Align.Right },
                                new Cell($"{item.LocalPP - item.LivePP:F1}") { Align = Align.Right },
                                new Cell($"{liveOrdered.IndexOf(item) - displayOrder.IndexOf(item):+0;-0;-}") { Align = Align.Center },
                            })
                        }
                    })
                );
            }
        }

        private static async Task<Dictionary<int, float[]>> createMapEmbeddingsAsync(string path)
        {
            if (!path.EndsWith(".parquet", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Unsupported embeddings file '{path}': expected a .parquet file.");

            using var stream = File.OpenRead(path);
            await using var reader = await ParquetReader.CreateAsync(stream).ConfigureAwait(false);
            var fields = reader.Schema.GetDataFields();
            var idField = fields.First(f => f.Name == "beatmap_id");
            var elementField = fields.First(f => f.Name == "element");
            var scaleField = fields.First(f => f.Name == "scale");
            var result = new Dictionary<int, float[]>();

            const int embedding_dim = 256;

            for (int groupIndex = 0; groupIndex < reader.RowGroupCount; groupIndex++)
            {
                using var group = reader.OpenRowGroupReader(groupIndex);
                long?[] ids = new long?[group.RowCount];
                await group.ReadAsync<long>(idField, ids).ConfigureAwait(false);
                float?[] scales = new float?[group.RowCount];
                await group.ReadAsync<float>(scaleField, scales).ConfigureAwait(false);
                sbyte[] flat = new sbyte[group.RowCount * embedding_dim];
                int[] definitionLevels = new int[flat.Length];
                int[] repetitionLevels = new int[flat.Length];
                await group.ReadRawAsync<sbyte>(elementField, flat, definitionLevels, repetitionLevels).ConfigureAwait(false);

                for (long row = 0; row < group.RowCount; row++)
                {
                    if (ids[row] is not { } beatmapId || scales[row] is not { } scale)
                        continue;

                    float[] vector = new float[embedding_dim];
                    for (int i = 0; i < embedding_dim; i++)
                        vector[i] = flat[row * embedding_dim + i] * scale;
                    double norm = Math.Sqrt(vector.Sum(v => (double)v * v));
                    result[(int)beatmapId] = norm > 0 ? vector.Select(v => (float)(v / norm)).ToArray() : vector;
                }
            }

            return result;
        }

        private static string modeName(int legacyId) => legacyId switch
        {
            0 => "std",
            1 => "taiko",
            2 => "catch",
            3 => "mania",
            _ => throw new ArgumentException($"Invalid ruleset id: {legacyId}")
        };

        private static double liveWeightingTotal(IEnumerable<UserPlayInfo> plays)
        {
            double[] tops = plays.GroupBy(p => p.Beatmap.OnlineID)
                                 .Select(g => g.Max(p => p.LocalPP))
                                 .OrderByDescending(pp => pp)
                                 .ToArray();

            double total = 0;
            double factor = 1;

            foreach (double pp in tops)
            {
                total += pp * factor;
                factor *= 0.95;
            }

            return total;
        }

        private static double newWeightingTotal(
            List<UserPlayInfo> plays,
            Dictionary<int, float[]> embeddings,
            double power,
            out List<(UserPlayInfo Play, double DiscountedPp, double Contribution)> picks)
        {
            var current = plays.Select(p => p.LocalPP).ToList();
            bool[] used = new bool[plays.Count];

            picks = new List<(UserPlayInfo, double, double)>();
            double total = 0;

            for (int rank = 0; rank < plays.Count; rank++)
            {
                int best = -1;

                for (int i = 0; i < plays.Count; i++)
                {
                    if (used[i])
                        continue;

                    // Pick whichever map has the highest weighed PP.
                    if (best < 0 || current[i] > current[best])
                    {
                        best = i;
                    }
                }

                used[best] = true;
                double contribution = current[best] * Math.Pow(0.95, rank);
                total += contribution;
                picks.Add((plays[best], current[best], contribution));

                // Adjust all remaining plays down based on similarity to the map we just added.
                for (int i = 0; i < plays.Count; i++)
                {
                    if (used[i])
                        continue;

                    current[i] *= 1.0 - Math.Pow(similarity(plays[best], plays[i], embeddings), power);
                }
            }

            return total;
        }

        private static double similarity(UserPlayInfo scoreA, UserPlayInfo scoreB, Dictionary<int, float[]> embeddings)
        {
            if (embeddings.TryGetValue(scoreA.Beatmap.OnlineID, out float[]? weightsA)
                && embeddings.TryGetValue(scoreB.Beatmap.OnlineID, out float[]? weightsB)
                && weightsA.Length == weightsB.Length)
            {
                double dot = 0;

                for (int i = 0; i < weightsA.Length; i++)
                    dot += (double)weightsA[i] * weightsB[i];

                return Math.Clamp(dot, 0.0, 1.0);
            }

            return scoreA.Beatmap.OnlineID == scoreB.Beatmap.OnlineID ? 1.0 : 0.0;
        }
    }
}
