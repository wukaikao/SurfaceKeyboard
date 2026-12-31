using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace GlideKey
{
    readonly record struct LexEntry(string Text, int Weight);
    readonly record struct CandidateItem(string Text, int ReadingCount, bool ConsumesPending = false);

    // Pure managed Zhuyin (Bopomofo) syllable composer + clause-contextual negative log-prob
    // 2D beam Viterbi engine + right/left context re-ranking + personal bigram/unigram learning.
    sealed class ZhuyinEngine
    {
        const int MaxPhraseLen = 6;
        const int BeamWidth = 6;
        const int CandPerSpan = 5;
        const double TotalCorpusWeight = 50_000_000.0;
        const string Initials = "ㄅㄆㄇㄈㄉㄊㄋㄌㄍㄎㄏㄐㄑㄒㄓㄔㄕㄖㄗㄘㄙ";
        const string Medials = "ㄧㄨㄩ";
        const string Finals = "ㄚㄛㄜㄝㄞㄟㄠㄡㄢㄣㄤㄥㄦ";
        const string Tones = "ˊˇˋ˙";
        const string TerminalPunctuation = "。！？；!?;\r\n";

        static readonly (string Cue, string[] Partners)[] ClauseCorrelatives =
        {
            ("因為", new[] { "所以" }),
            ("雖然", new[] { "但是", "不過", "可是" }),
            ("如果", new[] { "就" }),
            ("假如", new[] { "就" }),
            ("只要", new[] { "就" }),
            ("只有", new[] { "才" }),
            ("不但", new[] { "而且" }),
            ("不僅", new[] { "而且" }),
            ("即使", new[] { "也" }),
            ("既然", new[] { "就" }),
            ("無論", new[] { "都" }),
            ("不管", new[] { "都" })
        };

        static readonly string UserFreqPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SurfaceKeyboard",
            "user_freq.json");

        static readonly string UserContextPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SurfaceKeyboard",
            "user_context.json");

        readonly Dictionary<string, LexEntry[]> lexicon;
        readonly Dictionary<string, LexEntry[]> tonelessPhrases;
        readonly Dictionary<string, int> phraseWeights;
        readonly Dictionary<long, int> charBigramWeights;
        readonly Dictionary<string, Dictionary<string, int>> userFreq;
        readonly Dictionary<string, Dictionary<string, int>> userBigram;
        readonly bool persistenceEnabled;
        readonly List<string> readings = new();
        string clauseContext = "";
        char initial, medial, final;

        sealed class BeamHypothesis
        {
            public double Score;
            public string TailContext = "";
            public string ClauseSoFar = "";
            public string Segment = "";
            public BeamHypothesis Prev;
        }

        public ZhuyinEngine(Dictionary<string, LexEntry[]> lexicon, bool enablePersistence = true)
        {
            this.lexicon = lexicon;
            persistenceEnabled = enablePersistence && !TabletSettingsStore.Disabled;
            tonelessPhrases = BuildTonelessIndex(lexicon);
            (phraseWeights, charBigramWeights) = BuildContextIndices(lexicon);
            userFreq = persistenceEnabled
                ? LoadUserMap(UserFreqPath)
                : new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
            userBigram = persistenceEnabled
                ? LoadUserMap(UserContextPath)
                : new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        }

        public static ZhuyinEngine FromResource(bool enablePersistence = true)
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream("GlideKey.assets.zhuyin.tsv.gz")
                ?? throw new InvalidOperationException("Missing embedded resource GlideKey.assets.zhuyin.tsv.gz");
            return FromGzipStream(stream, enablePersistence);
        }

        public static ZhuyinEngine FromGzipStream(Stream stream, bool enablePersistence = true)
        {
            using var gz = new GZipStream(stream, CompressionMode.Decompress);
            using var reader = new StreamReader(gz, Encoding.UTF8);
            var buckets = new Dictionary<string, List<LexEntry>>(StringComparer.Ordinal);
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Length == 0) continue;
                int t1 = line.IndexOf('\t');
                if (t1 <= 0) continue;
                int t2 = line.IndexOf('\t', t1 + 1);
                if (t2 <= t1 + 1) continue;
                string reading = line[..t1];
                string text = line[(t1 + 1)..t2];
                if (!int.TryParse(line.AsSpan(t2 + 1), out int weight)) weight = 1;
                if (!buckets.TryGetValue(reading, out var list))
                {
                    list = new List<LexEntry>();
                    buckets[reading] = list;
                }
                list.Add(new LexEntry(text, weight));
            }
            var dict = new Dictionary<string, LexEntry[]>(buckets.Count, StringComparer.Ordinal);
            foreach (var kv in buckets) dict[kv.Key] = kv.Value.ToArray();
            return new ZhuyinEngine(dict, enablePersistence);
        }

        static (Dictionary<string, int> Phrases, Dictionary<long, int> Bigrams) BuildContextIndices(Dictionary<string, LexEntry[]> source)
        {
            var phrases = new Dictionary<string, int>(source.Count, StringComparer.Ordinal);
            var bigrams = new Dictionary<long, int>(65536);

            foreach (var kv in source)
            {
                foreach (var entry in kv.Value)
                {
                    string t = entry.Text;
                    if (t.Length < 2) continue;

                    if (t.Length <= MaxPhraseLen)
                    {
                        phrases.TryGetValue(t, out int prev);
                        if (entry.Weight > prev) phrases[t] = entry.Weight;
                    }

                    if (entry.Weight >= 2)
                    {
                        for (int i = 0; i < t.Length - 1; i++)
                        {
                            long pair = PackPair(t[i], t[i + 1]);
                            bigrams.TryGetValue(pair, out int cur);
                            long sum = (long)cur + entry.Weight;
                            bigrams[pair] = sum > 50_000_000 ? 50_000_000 : (int)sum;
                        }
                    }
                }
            }
            return (phrases, bigrams);
        }

        static Dictionary<string, LexEntry[]> BuildTonelessIndex(Dictionary<string, LexEntry[]> source)
        {
            var buckets = new Dictionary<string, List<LexEntry>>(StringComparer.Ordinal);
            foreach (var kv in source)
            {
                int spaces = 0;
                foreach (char c in kv.Key) if (c == ' ') spaces++;
                if (spaces < 1 || spaces > 3) continue; // 2..4 syllable phrases

                string stripped = StripTones(kv.Key);
                foreach (var entry in kv.Value)
                {
                    if (entry.Weight < 10) break;
                    if (!buckets.TryGetValue(stripped, out var list))
                    {
                        list = new List<LexEntry>();
                        buckets[stripped] = list;
                    }
                    list.Add(entry);
                }
            }

            var index = new Dictionary<string, LexEntry[]>(buckets.Count, StringComparer.Ordinal);
            foreach (var kv in buckets)
            {
                index[kv.Key] = kv.Value
                    .GroupBy(e => e.Text, StringComparer.Ordinal)
                    .Select(g => g.OrderByDescending(e => e.Weight).First())
                    .OrderByDescending(e => e.Weight)
                    .Take(6)
                    .ToArray();
            }
            return index;
        }

        static long PackPair(char a, char b) => ((long)a << 16) | b;

        static string StripTones(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
                if (Tones.IndexOf(c) < 0) sb.Append(c);
            return sb.ToString();
        }

        public bool HasPendingSyllable => initial != '\0' || medial != '\0' || final != '\0';
        public bool IsComposing => readings.Count > 0 || HasPendingSyllable;
        public int ReadingCount => readings.Count;
        public string ClauseContext => clauseContext;

        public string CurrentSyllable
        {
            get
            {
                var sb = new StringBuilder(3);
                if (initial != '\0') sb.Append(initial);
                if (medial != '\0') sb.Append(medial);
                if (final != '\0') sb.Append(final);
                return sb.ToString();
            }
        }

        public static bool IsZhuyinChar(char c)
            => Initials.IndexOf(c) >= 0 || Medials.IndexOf(c) >= 0 || Finals.IndexOf(c) >= 0 || Tones.IndexOf(c) >= 0;

        static bool IsLiteralToken(string token) => string.IsNullOrEmpty(token) || !IsZhuyinChar(token[0]);
        static bool ContainsTerminalPunctuation(string s) => !string.IsNullOrEmpty(s) && s.IndexOfAny(TerminalPunctuation.ToCharArray()) >= 0;
        static bool IsContextJoinableChar(char c)
            => !char.IsWhiteSpace(c) && "，。、？！：；…,.?!:;()（）「」『』《》—·".IndexOf(c) < 0;

        public bool InputPhonabet(char c)
        {
            if (Initials.IndexOf(c) >= 0)
            {
                // Auto-advance 1st-tone syllable when user starts the next initial after medial/final
                if (initial != '\0' && (medial != '\0' || final != '\0'))
                {
                    readings.Add(CurrentSyllable);
                    medial = final = '\0';
                }
                initial = c;
                return true;
            }
            if (Medials.IndexOf(c) >= 0) { medial = c; return true; }
            if (Finals.IndexOf(c) >= 0) { final = c; return true; }
            if (Tones.IndexOf(c) >= 0)
            {
                if (!HasPendingSyllable) return false;
                readings.Add(CurrentSyllable + c);
                initial = medial = final = '\0';
                return true;
            }
            return false;
        }

        public void InputPunctuation(char p)
        {
            if (HasPendingSyllable)
            {
                readings.Add(CurrentSyllable);
                initial = medial = final = '\0';
            }
            readings.Add(p.ToString());
        }

        public string InputSpace()
        {
            if (HasPendingSyllable)
            {
                readings.Add(CurrentSyllable);
                initial = medial = final = '\0';
                return null;
            }
            if (readings.Count > 0)
                return CommitAll();
            NotifyExternalText(" ");
            return " ";
        }

        public bool Backspace()
        {
            if (final != '\0') { final = '\0'; return true; }
            if (medial != '\0') { medial = '\0'; return true; }
            if (initial != '\0') { initial = '\0'; return true; }
            if (readings.Count > 0) { readings.RemoveAt(readings.Count - 1); return true; }
            return false;
        }

        public void ClearComposition()
        {
            readings.Clear();
            initial = medial = final = '\0';
        }

        public void ClearClauseContext() => clauseContext = "";

        public void PopClauseContextChar()
        {
            if (clauseContext.Length > 0)
                clauseContext = clauseContext[..^1];
        }

        public void NotifyExternalText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            AppendClauseContext(text);
        }

        public void Clear()
        {
            ClearComposition();
            ClearClauseContext();
        }

        void AppendClauseContext(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            int lastTerm = text.LastIndexOfAny(TerminalPunctuation.ToCharArray());
            if (lastTerm >= 0)
            {
                string after = text[(lastTerm + 1)..];
                clauseContext = after.Length > 24 ? after[^24..] : after;
                return;
            }
            string combined = clauseContext + text;
            clauseContext = combined.Length > 24 ? combined[^24..] : combined;
        }

        static string TakeRight(string s, int maxLen)
            => string.IsNullOrEmpty(s) ? "" : (s.Length > maxLen ? s[^maxLen..] : s);

        public string GetCompositionPreview()
        {
            string head = readings.Count > 0 ? BestSentence(readings, clauseContext) : "";
            string tail = CurrentSyllable;
            if (head.Length == 0) return tail;
            if (tail.Length == 0) return head;
            return head + " " + tail;
        }

        public List<CandidateItem> GetCandidates(int max = 36)
        {
            var result = new List<CandidateItem>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void Add(string text, int count, bool consumesPending = false)
            {
                if (result.Count < max && !string.IsNullOrEmpty(text) && seen.Add(text))
                    result.Add(new CandidateItem(text, count, consumesPending));
            }

            void AddContextRanked(
                string key,
                int count,
                bool consumesPending,
                string leftCtx,
                IReadOnlyList<string> rightCands,
                int takeLimit = int.MaxValue)
            {
                var cands = CollectSpanCandidates(key, count, int.MaxValue);
                if (cands.Count == 0) return;

                string leftTail = TakeRight(leftCtx, 6);
                IEnumerable<string> ordered;
                if (string.IsNullOrEmpty(leftCtx) && (rightCands == null || rightCands.Count == 0))
                {
                    ordered = cands.Select(c => c.Text);
                }
                else
                {
                    ordered = cands
                        .OrderByDescending(c => c.BaseScore
                            + ContextTransitionScore(leftTail, c.Text, leftCtx)
                            + RightContextScore(c.Text, rightCands))
                        .ThenByDescending(c => c.BaseScore)
                        .Select(c => c.Text);
                }

                int added = 0;
                foreach (var text in ordered)
                {
                    Add(text, count, consumesPending);
                    if (++added >= takeLimit || result.Count >= max) return;
                }
            }

            if (readings.Count == 0)
            {
                string syl = CurrentSyllable;
                if (syl.Length > 0)
                {
                    AddContextRanked(syl, 0, consumesPending: true, clauseContext, null);
                    if (result.Count < max)
                    {
                        foreach (char tone in Tones)
                        {
                            AddContextRanked(syl + tone, 0, consumesPending: true, clauseContext, null, takeLimit: 2);
                            if (result.Count >= max) break;
                        }
                    }
                }
                return result;
            }

            // Live partial-syllable phrase prediction across contiguous trailing Zhuyin (works after commas too)
            if (HasPendingSyllable && !IsLiteralToken(readings[^1]))
            {
                string pending = CurrentSyllable;
                int tailStart = readings.Count;
                while (tailStart > 0 && !IsLiteralToken(readings[tailStart - 1])) tailStart--;
                int tailLen = readings.Count - tailStart;
                int maxWin = Math.Min(tailLen, MaxPhraseLen - 1);

                for (int winLen = maxWin; winLen >= 1 && result.Count < max; winLen--)
                {
                    int winStart = readings.Count - winLen;
                    string prefixText = winStart > 0
                        ? BestSentence(readings.Take(winStart).ToList(), clauseContext)
                        : "";
                    string combinedCtx = clauseContext + prefixText;
                    string tailReadings = JoinRange(readings, winStart, winLen);
                    string exactPendingKey = tailReadings + " " + pending;

                    var exactCands = CollectSpanCandidates(exactPendingKey, readings.Count, 4);
                    foreach (var ec in exactCands.OrderByDescending(c => c.BaseScore + ContextTransitionScore(TakeRight(combinedCtx, 6), c.Text, combinedCtx)))
                    {
                        Add(prefixText + ec.Text, readings.Count, consumesPending: true);
                        if (result.Count >= max) break;
                    }

                    if (winLen + 1 is >= 2 and <= 4 && result.Count < max)
                    {
                        string tonelessKey = StripTones(tailReadings) + " " + pending;
                        if (tonelessPhrases.TryGetValue(tonelessKey, out var tEntries))
                        {
                            string tailLeft = TakeRight(combinedCtx, 6);
                            foreach (var entry in tEntries.OrderByDescending(e =>
                                ScoreSegment(e.Weight, winLen + 1, 0) + ContextTransitionScore(tailLeft, e.Text, combinedCtx)))
                            {
                                Add(prefixText + entry.Text, readings.Count, consumesPending: true);
                                if (result.Count >= max) break;
                            }
                        }
                    }
                }
            }

            if (readings.Count >= 2)
                Add(BestSentence(readings, clauseContext), readings.Count);

            int zhuyinPrefixLen = 0;
            while (zhuyinPrefixLen < readings.Count && !IsLiteralToken(readings[zhuyinPrefixLen]))
                zhuyinPrefixLen++;
            bool hasLiteral = zhuyinPrefixLen < readings.Count;

            if (!hasLiteral && readings.Count <= MaxPhraseLen)
            {
                string fullKey = string.Join(' ', readings);
                AddContextRanked(fullKey, readings.Count, consumesPending: false, clauseContext, null);
            }

            int maxPrefix = Math.Min(zhuyinPrefixLen, MaxPhraseLen);
            if (!hasLiteral && maxPrefix == readings.Count) maxPrefix--;
            for (int len = maxPrefix; len >= 2 && result.Count < max; len--)
            {
                var rightCands = GetRightLookaheadStrings(len);
                AddContextRanked(JoinRange(readings, 0, len), len, consumesPending: false, clauseContext, rightCands, takeLimit: 6);
            }

            if (IsLiteralToken(readings[0]))
            {
                Add(readings[0], 1);
            }
            else
            {
                var rightCands = GetRightLookaheadStrings(1);
                AddContextRanked(readings[0], 1, consumesPending: false, clauseContext, rightCands);
            }

            if (result.Count == 0) Add(readings[0], 1);
            return result;

            IReadOnlyList<string> GetRightLookaheadStrings(int nextIndex)
            {
                if (nextIndex >= readings.Count || IsLiteralToken(readings[nextIndex])) return null;
                return CollectSpanCandidates(readings[nextIndex], 1, 4).Select(c => c.Text).ToArray();
            }
        }

        public string SelectCandidate(CandidateItem item)
        {
            bool hasJoinableCtx = !string.IsNullOrEmpty(clauseContext) && IsContextJoinableChar(clauseContext[^1]);

            if (item.ConsumesPending)
            {
                if (item.ReadingCount > 0 && item.ReadingCount <= readings.Count)
                {
                    if (!readings.Take(item.ReadingCount).Any(IsLiteralToken))
                    {
                        string exactKey = JoinRange(readings, 0, item.ReadingCount) + " " + CurrentSyllable;
                        if (lexicon.TryGetValue(exactKey, out var entries) && entries.Any(e => e.Text == item.Text))
                            RecordSelection(exactKey, item.Text);
                    }
                    RecordContextTransition(clauseContext, item.Text);
                }
                else if (item.ReadingCount == 0 && HasPendingSyllable)
                {
                    string syl = CurrentSyllable;
                    if (!hasJoinableCtx && lexicon.TryGetValue(syl, out var entries) && entries.Any(e => e.Text == item.Text))
                        RecordSelection(syl, item.Text);
                    RecordContextTransition(clauseContext, item.Text);
                }

                if (item.ReadingCount > 0)
                {
                    int remove = Math.Min(item.ReadingCount, readings.Count);
                    readings.RemoveRange(0, remove);
                }
                initial = medial = final = '\0';
                AppendClauseContext(item.Text);
                return item.Text;
            }

            if (item.ReadingCount <= 0)
            {
                initial = medial = final = '\0';
                AppendClauseContext(item.Text);
                return item.Text;
            }

            int count = Math.Min(item.ReadingCount, readings.Count);
            if ((count > 1 || !hasJoinableCtx) && count <= MaxPhraseLen && !readings.Take(count).Any(IsLiteralToken))
                RecordSelection(JoinRange(readings, 0, count), item.Text);
            RecordContextTransition(clauseContext, item.Text);
            readings.RemoveRange(0, count);
            AppendClauseContext(item.Text);
            return item.Text;
        }

        public string CommitAll()
        {
            var sb = new StringBuilder();
            if (readings.Count > 0) sb.Append(BestSentence(readings, clauseContext));
            if (HasPendingSyllable) sb.Append(CurrentSyllable);
            string committed = sb.ToString();
            ClearComposition();
            AppendClauseContext(committed);
            return committed;
        }

        void RecordSelection(string readingKey, string text)
        {
            if (string.IsNullOrEmpty(readingKey) || string.IsNullOrEmpty(text)) return;
            IncrementMapEntry(userFreq, readingKey, text);
            if (persistenceEnabled) SaveUserMap(UserFreqPath, userFreq);
        }

        void RecordContextTransition(string leftCtx, string candText)
        {
            if (string.IsNullOrEmpty(leftCtx) || string.IsNullOrEmpty(candText)) return;
            if (candText.Length > MaxPhraseLen || !IsContextJoinableChar(leftCtx[^1]) || !IsContextJoinableChar(candText[0]))
                return;

            string k1 = leftCtx[^1..];
            IncrementMapEntry(userBigram, k1, candText);
            if (leftCtx.Length >= 2 && IsContextJoinableChar(leftCtx[^2]))
                IncrementMapEntry(userBigram, leftCtx[^2..], candText);

            if (persistenceEnabled) SaveUserMap(UserContextPath, userBigram);
        }

        static void IncrementMapEntry(Dictionary<string, Dictionary<string, int>> outer, string key, string value)
        {
            if (!outer.TryGetValue(key, out var map))
            {
                if (outer.Count >= 2000)
                {
                    var oldest = outer.Keys.FirstOrDefault();
                    if (oldest != null) outer.Remove(oldest);
                }
                map = new Dictionary<string, int>(StringComparer.Ordinal);
                outer[key] = map;
            }
            map.TryGetValue(value, out int cur);
            map[value] = Math.Min(1000, cur + 1);
        }

        static double ScoreSegment(int weight, int sylLen, int userBoost)
        {
            double score = Math.Log10(Math.Max(1.0, weight) / TotalCorpusWeight);
            if (sylLen > 1) score += (sylLen - 1) * 0.45;
            if (userBoost > 0) score += Math.Min(4.5, 2.2 + Math.Log10(userBoost + 1.0) * 1.5);
            return score;
        }

        double ContextTransitionScore(string leftTail, string candText, string fullClausePrefix)
        {
            if (string.IsNullOrEmpty(candText)) return 0.0;
            double score = 0.0;

            if (!string.IsNullOrEmpty(leftTail) &&
                IsContextJoinableChar(leftTail[^1]) &&
                IsContextJoinableChar(candText[0]))
            {
                int bestJoinWeight = 0;
                int maxLeftSuffix = Math.Min(4, leftTail.Length);
                for (int sl = 1; sl <= maxLeftSuffix; sl++)
                {
                    if (!IsContextJoinableChar(leftTail[leftTail.Length - sl])) break;
                    if (sl + candText.Length > MaxPhraseLen) break;
                    string joined = string.Concat(leftTail.AsSpan(leftTail.Length - sl), candText);
                    if (phraseWeights.TryGetValue(joined, out int pw) && pw > bestJoinWeight)
                        bestJoinWeight = pw;
                }

                if (bestJoinWeight > 0)
                    score += 1.2 + Math.Log10(bestJoinWeight + 1.0) * 0.42;

                if (charBigramWeights.TryGetValue(PackPair(leftTail[^1], candText[0]), out int biW) && biW > 0)
                {
                    score += bestJoinWeight == 0
                        ? Math.Min(1.2, Math.Log10(biW + 1.0) * 0.25)
                        : Math.Min(0.35, Math.Log10(biW + 1.0) * 0.08);
                }

                int bestUserCnt = 0;
                if (leftTail.Length >= 2 && IsContextJoinableChar(leftTail[^2]) &&
                    userBigram.TryGetValue(leftTail[^2..], out var uMap2) &&
                    uMap2.TryGetValue(candText, out int c2))
                {
                    bestUserCnt = Math.Max(bestUserCnt, c2);
                }
                if (userBigram.TryGetValue(leftTail[^1..], out var uMap1) &&
                    uMap1.TryGetValue(candText, out int c1))
                {
                    bestUserCnt = Math.Max(bestUserCnt, c1);
                }
                if (bestUserCnt > 0)
                    score += Math.Min(2.8, 1.4 + Math.Log10(bestUserCnt + 1.0) * 1.1);
            }

            if (!string.IsNullOrEmpty(fullClausePrefix))
            {
                foreach (var (cue, partners) in ClauseCorrelatives)
                {
                    if (!fullClausePrefix.Contains(cue, StringComparison.Ordinal)) continue;
                    foreach (var p in partners)
                    {
                        if (candText == p && !fullClausePrefix.Contains(p, StringComparison.Ordinal))
                        {
                            score += 1.8;
                            return score;
                        }
                    }
                }
            }

            return score;
        }

        double RightContextScore(string candText, IReadOnlyList<string> nextRightCands)
        {
            if (string.IsNullOrEmpty(candText) || nextRightCands == null || nextRightCands.Count == 0 ||
                !IsContextJoinableChar(candText[^1]))
                return 0.0;

            double best = 0.0;
            foreach (var r in nextRightCands)
            {
                if (string.IsNullOrEmpty(r) || !IsContextJoinableChar(r[0])) continue;
                double s = 0.0;
                if (candText.Length + r.Length <= MaxPhraseLen &&
                    phraseWeights.TryGetValue(candText + r, out int pw) && pw > 0)
                {
                    s = 1.2 + Math.Log10(pw + 1.0) * 0.42;
                }
                if (charBigramWeights.TryGetValue(PackPair(candText[^1], r[0]), out int biW) && biW > 0)
                {
                    s += s == 0.0
                        ? Math.Min(1.2, Math.Log10(biW + 1.0) * 0.25)
                        : Math.Min(0.35, Math.Log10(biW + 1.0) * 0.08);
                }
                double scaled = s * 0.85;
                if (scaled > best) best = scaled;
            }
            return best;
        }

        List<(string Text, double BaseScore)> CollectSpanCandidates(string key, int sylLen, int limit)
        {
            lexicon.TryGetValue(key, out var list);
            userFreq.TryGetValue(key, out var uMap);

            var cands = new List<(string Text, double BaseScore)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            if (uMap != null && uMap.Count > 0)
            {
                foreach (var ukv in uMap.OrderByDescending(x => x.Value))
                {
                    int baseW = 2;
                    if (list != null)
                    {
                        for (int k = 0; k < list.Length; k++)
                        {
                            if (list[k].Text == ukv.Key) { baseW = list[k].Weight; break; }
                        }
                    }
                    double s = ScoreSegment(baseW, sylLen, ukv.Value);
                    if (seen.Add(ukv.Key))
                        cands.Add((ukv.Key, s));
                }
            }

            if (list != null)
            {
                for (int k = 0; k < list.Length && cands.Count < Math.Max(limit * 2, 16); k++)
                {
                    if (seen.Add(list[k].Text))
                    {
                        int uBoost = 0;
                        uMap?.TryGetValue(list[k].Text, out uBoost);
                        cands.Add((list[k].Text, ScoreSegment(list[k].Weight, sylLen, uBoost)));
                    }
                }
            }

            if (cands.Count > 1)
                cands.Sort((a, b) => b.BaseScore.CompareTo(a.BaseScore));
            if (cands.Count > limit)
                cands.RemoveRange(limit, cands.Count - limit);
            return cands;
        }

        string BestSentence(IReadOnlyList<string> syls, string leftCtx = "")
        {
            int n = syls.Count;
            if (n == 0) return "";

            var beams = new List<BeamHypothesis>[n + 1];
            for (int i = 0; i <= n; i++) beams[i] = new List<BeamHypothesis>(BeamWidth);

            string initClause = TakeRight(leftCtx, 24);
            beams[0].Add(new BeamHypothesis
            {
                Score = 0.0,
                TailContext = TakeRight(initClause, 6),
                ClauseSoFar = initClause
            });

            void PushBeam(int targetIdx, BeamHypothesis hyp)
            {
                var list = beams[targetIdx];
                list.Add(hyp);
                if (list.Count > BeamWidth * 2)
                    PruneBeam(list);
            }

            for (int i = 0; i < n; i++)
            {
                var curBeam = beams[i];
                if (curBeam.Count == 0) continue;
                PruneBeam(curBeam);

                if (IsLiteralToken(syls[i]))
                {
                    string lit = syls[i];
                    bool term = ContainsTerminalPunctuation(lit);
                    foreach (var h in curBeam)
                    {
                        string nextClause = term ? "" : TakeRight(h.ClauseSoFar + lit, 24);
                        PushBeam(i + 1, new BeamHypothesis
                        {
                            Score = h.Score,
                            TailContext = term ? "" : TakeRight(h.TailContext + lit, 6),
                            ClauseSoFar = nextClause,
                            Segment = lit,
                            Prev = h
                        });
                    }
                    continue;
                }

                int limit = Math.Min(MaxPhraseLen, n - i);
                for (int len = 1; len <= limit; len++)
                {
                    if (IsLiteralToken(syls[i + len - 1])) break;
                    string key = JoinRange(syls, i, len);
                    var spanCands = CollectSpanCandidates(key, len, CandPerSpan);

                    if (spanCands.Count > 0)
                    {
                        foreach (var h in curBeam)
                        {
                            foreach (var cand in spanCands)
                            {
                                double trans = ContextTransitionScore(h.TailContext, cand.Text, h.ClauseSoFar);
                                string nextTail = TakeRight(h.TailContext + cand.Text, 6);
                                string nextClause = TakeRight(h.ClauseSoFar + cand.Text, 24);
                                PushBeam(i + len, new BeamHypothesis
                                {
                                    Score = h.Score + cand.BaseScore + trans,
                                    TailContext = nextTail,
                                    ClauseSoFar = nextClause,
                                    Segment = cand.Text,
                                    Prev = h
                                });
                            }
                        }
                    }
                    else if (len == 1)
                    {
                        string raw = syls[i];
                        foreach (var h in curBeam)
                        {
                            PushBeam(i + 1, new BeamHypothesis
                            {
                                Score = h.Score - 12.0,
                                TailContext = "",
                                ClauseSoFar = TakeRight(h.ClauseSoFar + raw, 24),
                                Segment = raw,
                                Prev = h
                            });
                        }
                    }
                }
            }

            var finalBeam = beams[n];
            if (finalBeam.Count == 0) return string.Concat(syls);
            PruneBeam(finalBeam);

            var parts = new Stack<string>();
            for (var cur = finalBeam[0]; cur != null && cur.Prev != null; cur = cur.Prev)
                parts.Push(cur.Segment);
            return string.Concat(parts);
        }

        static void PruneBeam(List<BeamHypothesis> list)
        {
            if (list.Count <= 1) return;
            list.Sort((a, b) => b.Score.CompareTo(a.Score));
            var deduped = new List<BeamHypothesis>(BeamWidth);
            var seenTails = new HashSet<string>(StringComparer.Ordinal);
            foreach (var h in list)
            {
                string key = TakeRight(h.TailContext, 2);
                if (seenTails.Add(key))
                {
                    deduped.Add(h);
                    if (deduped.Count >= BeamWidth) break;
                }
            }
            list.Clear();
            list.AddRange(deduped);
        }

        static Dictionary<string, Dictionary<string, int>> LoadUserMap(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, int>>>(
                        File.ReadAllText(path));
                    if (loaded != null)
                        return new Dictionary<string, Dictionary<string, int>>(loaded, StringComparer.Ordinal);
                }
            }
            catch { }
            return new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        }

        static void SaveUserMap(string path, Dictionary<string, Dictionary<string, int>> map)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(map));
            }
            catch { }
        }

        static string JoinRange(IReadOnlyList<string> syls, int start, int len)
        {
            if (len == 1) return syls[start];
            var sb = new StringBuilder();
            for (int i = 0; i < len; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(syls[start + i]);
            }
            return sb.ToString();
        }
    }
}
