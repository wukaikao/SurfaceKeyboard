using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Forms;

namespace GlideKey
{
    static class TabletTests
    {
        const int WM_MOUSEACTIVATE = 0x0021, WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202;

        public static int Run(TextWriter output, bool desktop, bool logicOnly = false)
        {
            TabletSettingsStore.Disabled = true;
            var checks = new List<(string Name, bool Passed)>();

            checks.AddRange(RunLayoutChecks());
            checks.AddRange(RunZhuyinChecks());
            checks.AddRange(RunChineseConversionChecks());
            checks.AddRange(RunSettingsAndLiftChecks());
            checks.AddRange(RunTouchInvocationChecks());
            if (!logicOnly)
            {
                checks.AddRange(RunPaneSmoke(output));
                if (desktop)
                    checks.Add(("tablet panes + popup preserve focus and deliver text/flick/emoji", CheckDesktop(output)));
            }

            foreach (var (name, passed) in checks)
                output.WriteLine($"{(passed ? "PASS" : "FAIL")} {name}");
            output.Flush();
            return checks.All(c => c.Passed) ? 0 : 1;
        }

        static IEnumerable<(string Name, bool Passed)> RunLayoutChecks()
        {
            string[] forbidden = { "ctrl", "alt", "win", "f1", "f2", "f12", "esc", "pg up", "pg dn", "↑" };
            foreach (bool split in new[] { false, true })
            {
                string mode = split ? "portrait-split" : "full-width";

                // Zhuyin Daqian 4-row + Microsoft Bopomofo VK mapping
                var zy = TabletLayout.Get(zhuyin: true, KeyboardPage.Letters, split);
                var zyKeys = zy.Left.SelectMany(r => r).Concat(zy.Right.SelectMany(r => r)).ToArray();
                var sample = new[] { "ㄋ", "ㄧ", "ˇ" }.Select(lbl => zyKeys.Single(k => k.Label == lbl)).ToArray();
                var events = new List<KeyEv>();
                foreach (var k in sample) Injector.AppendTap(events, k.VirtualKey);
                yield return ($"{mode} ㄋㄧˇ virtual keys",
                    Injector.Describe(events) == "53v 53^ 55v 55^ 33v 33^" && events.All(e => e.unicode == 0));

                yield return ($"{mode} zhuyin includes ㄦ and all tones",
                    zyKeys.Count(k => k.Label == "ㄦ" && k.VirtualKey == 0xBD) == 1 &&
                    new[] { "ˊ", "ˇ", "ˋ", "˙", "注音" }.All(lbl => zyKeys.Any(k => k.Label == lbl)));

                if (!split)
                {
                    yield return ("full-width zhuyin places ㄦ at Row 1 right edge, ㄈ at Row 4 start, ⌫ at Row 4 end, and no Shift key",
                        zy.Left[0][^1].Label == "ㄦ" && zy.Left[0][^1].VirtualKey == 0xBD &&
                        zy.Left[3][0].Label == "ㄈ" &&
                        zy.Left[3][^1].Action == "backspace" &&
                        !zyKeys.Any(k => k.Action == "shift"));
                }
                else
                {
                    yield return ("portrait-split zhuyin starts Row 4 with ㄈ and has no Shift key",
                        zy.Left[3][0].Label == "ㄈ" &&
                        !zyKeys.Any(k => k.Action == "shift"));
                }

                var wuKey = zyKeys.Single(k => k.Label == "ㄨ");
                var neutralKey = zyKeys.Single(k => k.Label == "˙");
                yield return ($"{mode} zhuyin keys expose hold left/right English and symbol pairs",
                    wuKey.SubLabel == "J" && wuKey.HoldLeftChar == 'J' && wuKey.HoldRightChar == 'j' &&
                    neutralKey.HoldLeftChar == '&' && neutralKey.HoldRightChar == '7' &&
                    Enumerable.Range('A', 26).All(ch =>
                        zyKeys.Any(k => k.HoldLeftChar == (char)ch && k.HoldRightChar == char.ToLowerInvariant((char)ch))));

                // English 3-row letters + Flick digits 1..0
                var en = TabletLayout.Get(zhuyin: false, KeyboardPage.Letters, split);
                var enKeys = en.Left.SelectMany(r => r).Concat(en.Right.SelectMany(r => r)).ToArray();
                yield return ($"{mode} english row1 has flick digits 1..0",
                    "1234567890".All(d => enKeys.Any(k => k.FlickChar == d)));

                // Symbols & Emoji pages
                var sym1 = TabletLayout.Get(zhuyin: false, KeyboardPage.Symbols1, split);
                var sym2 = TabletLayout.Get(zhuyin: false, KeyboardPage.Symbols2, split);
                var emoji = TabletLayout.Get(zhuyin: false, KeyboardPage.Emoji, split);
                var emojiKeys = emoji.Left.SelectMany(r => r).Concat(emoji.Right.SelectMany(r => r)).ToArray();
                yield return ($"{mode} emoji page contains unicode emojis",
                    emojiKeys.Any(k => k.Text == "😀") && emojiKeys.Any(k => k.Text == "❤️"));

                // Verify zero desktop clutter across all pages
                var allLabels = new[] { zy, en, sym1, sym2, emoji }
                    .SelectMany(p => p.Left.Concat(p.Right))
                    .SelectMany(r => r)
                    .Select(k => k.Label.ToLowerInvariant())
                    .ToArray();
                yield return ($"{mode} has zero desktop clutter keys (ctrl/alt/win/F-keys)",
                    !allLabels.Any(l => forbidden.Contains(l)));
            }

            var zySimp = TabletLayout.Get(zhuyin: true, KeyboardPage.Letters, split: false, simplified: true);
            var zySimpKeys = zySimp.Left.SelectMany(r => r).Concat(zySimp.Right.SelectMany(r => r)).ToArray();
            var zyTrad = TabletLayout.Get(zhuyin: true, KeyboardPage.Letters, split: false, simplified: false);
            var zyTradKeys = zyTrad.Left.SelectMany(r => r).Concat(zyTrad.Right.SelectMany(r => r)).ToArray();
            yield return ("simplified mode updates Zhuyin spacebar label to 注音(简)",
                zySimpKeys.Any(k => k.Action == "space" && k.Label == "注音(简)") &&
                zyTradKeys.Any(k => k.Action == "space" && k.Label == "注音"));
        }

        static IEnumerable<(string Name, bool Passed)> RunChineseConversionChecks()
        {
            string simp = ChineseConverter.ToSimplified("繁體中文自動選字電腦鍵盤");
            yield return ("ChineseConverter.ToSimplified converts Traditional to Simplified",
                simp == "繁体中文自动选字电脑键盘");

            string trad = ChineseConverter.ToTraditional("繁体中文自动选字电脑键盘");
            yield return ("ChineseConverter.ToTraditional converts Simplified to Traditional",
                trad == "繁體中文自動選字電腦鍵盤");

            string mixed = ChineseConverter.ToSimplified("SurfaceKeyboard 123 測試!");
            yield return ("ChineseConverter preserves ASCII punctuation and letters",
                mixed == "SurfaceKeyboard 123 测试!");

            yield return ("ChineseConverter handles empty and null input cleanly",
                ChineseConverter.ToSimplified("") == "" &&
                ChineseConverter.ToTraditional(null) == "");
        }

        static IEnumerable<(string Name, bool Passed)> RunZhuyinChecks()
        {
            var engine = ZhuyinEngine.FromResource(enablePersistence: false);

            // ㄋㄧˇ -> 你
            engine.InputPhonabet('ㄋ');
            engine.InputPhonabet('ㄧ');
            engine.InputPhonabet('ˇ');
            var c1 = engine.GetCandidates();
            yield return ("zhuyin ㄋㄧˇ suggests 你", c1.Any(c => c.Text == "你"));

            // ㄋㄧˇ ㄏㄠˇ -> 你好
            engine.InputPhonabet('ㄏ');
            engine.InputPhonabet('ㄠ');
            engine.InputPhonabet('ˇ');
            var c2 = engine.GetCandidates();
            yield return ("zhuyin ㄋㄧˇ ㄏㄠˇ top candidate is 你好", c2.Count > 0 && c2[0].Text == "你好");
            yield return ("zhuyin composition preview contains 你好", engine.GetCompositionPreview().Contains("你好"));
            yield return ("zhuyin CommitAll outputs 你好 and resets", engine.CommitAll() == "你好" && !engine.IsComposing);

            // ㄐㄧㄣ (1st tone via space) ㄊㄧㄢ (1st tone via space) -> 今天
            engine.InputPhonabet('ㄐ');
            engine.InputPhonabet('ㄧ');
            engine.InputPhonabet('ㄣ');
            string s1 = engine.InputSpace();
            engine.InputPhonabet('ㄊ');
            engine.InputPhonabet('ㄧ');
            engine.InputPhonabet('ㄢ');
            string s2 = engine.InputSpace();
            var c3 = engine.GetCandidates();
            yield return ("zhuyin ㄐㄧㄣ ㄊㄧㄢ (1st tones via space) -> 今天",
                s1 == null && s2 == null && c3.Count > 0 && c3[0].Text == "今天");
            engine.Clear();

            // Multi-word sentences via negative log-probability Viterbi DP
            static void TypeWord(ZhuyinEngine e, params string[] syls)
            {
                foreach (var syl in syls)
                {
                    bool hasTone = "ˊˇˋ˙".IndexOf(syl[^1]) >= 0;
                    foreach (char ch in syl) e.InputPhonabet(ch);
                    if (!hasTone) e.InputSpace();
                }
            }

            TypeWord(engine, "ㄐㄧㄣ", "ㄊㄧㄢ", "ㄊㄧㄢ", "ㄑㄧˋ", "ㄏㄣˇ", "ㄏㄠˇ");
            yield return ("zhuyin sentence ㄐㄧㄣ ㄊㄧㄢ ㄊㄧㄢ ㄑㄧˋ ㄏㄣˇ ㄏㄠˇ -> 今天天氣很好",
                engine.CommitAll() == "今天天氣很好");

            TypeWord(engine, "ㄗˋ", "ㄉㄨㄥˋ", "ㄒㄩㄢˇ", "ㄗˋ");
            yield return ("zhuyin phrase ㄗˋ ㄉㄨㄥˋ ㄒㄩㄢˇ ㄗˋ -> 自動選字",
                engine.CommitAll() == "自動選字");

            TypeWord(engine, "ㄘㄜˋ", "ㄕˋ", "ㄐㄧㄢˋ", "ㄆㄢˊ");
            yield return ("zhuyin phrase ㄘㄜˋ ㄕˋ ㄐㄧㄢˋ ㄆㄢˊ -> 測試鍵盤",
                engine.CommitAll() == "測試鍵盤");

            // Live partial-syllable prediction: ㄋㄧˇ + pending ㄏㄠ -> 你好 (ConsumesPending)
            engine.InputPhonabet('ㄋ'); engine.InputPhonabet('ㄧ'); engine.InputPhonabet('ˇ');
            engine.InputPhonabet('ㄏ'); engine.InputPhonabet('ㄠ');
            var cPartial = engine.GetCandidates();
            var partialHit = cPartial.FirstOrDefault(c => c.Text == "你好" && c.ConsumesPending);
            string partialOut = partialHit.Text != null ? engine.SelectCandidate(partialHit) : "";
            yield return ("zhuyin live partial prediction ㄋㄧˇ + ㄏㄠ suggests and commits 你好",
                partialOut == "你好" && !engine.IsComposing);
            engine.Clear();

            // Personal user learning: pick 妳 on ㄋㄧˇ, then next ㄋㄧˇ promotes 妳 to #1
            engine.InputPhonabet('ㄋ'); engine.InputPhonabet('ㄧ'); engine.InputPhonabet('ˇ');
            var cLearn = engine.GetCandidates();
            var altItem = cLearn.FirstOrDefault(c => c.Text == "妳");
            if (altItem.Text != null) engine.SelectCandidate(altItem);
            engine.Clear();
            engine.InputPhonabet('ㄋ'); engine.InputPhonabet('ㄧ'); engine.InputPhonabet('ˇ');
            var cLearned = engine.GetCandidates();
            yield return ("zhuyin user learning promotes selected 妳 to top candidate and CommitAll",
                cLearned.Count > 0 && cLearned[0].Text == "妳" && engine.CommitAll() == "妳");

            // ㄊㄞˊ ㄨㄢ -> 台灣
            engine.InputPhonabet('ㄊ');
            engine.InputPhonabet('ㄞ');
            engine.InputPhonabet('ˊ');
            engine.InputPhonabet('ㄨ');
            engine.InputPhonabet('ㄢ');
            engine.InputSpace();
            var c4 = engine.GetCandidates();
            yield return ("zhuyin ㄊㄞˊ ㄨㄢ -> 台灣", c4.Any(c => c.Text == "台灣"));
            engine.Clear();

            // Slot replacement: ㄅ -> ㄆ + ㄚ + ˋ = ㄆㄚˋ
            engine.InputPhonabet('ㄅ');
            engine.InputPhonabet('ㄆ');
            engine.InputPhonabet('ㄚ');
            engine.InputPhonabet('ˋ');
            var c5 = engine.GetCandidates();
            yield return ("zhuyin slot replacement ㄅ->ㄆㄚˋ", c5.Any(c => c.Text == "怕"));
            engine.Clear();

            // Backspace semantics
            engine.InputPhonabet('ㄋ');
            engine.InputPhonabet('ㄧ');
            engine.InputPhonabet('ˇ');
            engine.InputPhonabet('ㄇ');
            engine.InputPhonabet('ㄚ');
            bool b1 = engine.Backspace(); // removes ㄚ
            bool b2 = engine.Backspace(); // removes ㄇ
            bool b3 = engine.Backspace(); // removes ㄋㄧˇ
            bool b4 = engine.Backspace(); // empty -> false
            yield return ("zhuyin Backspace peels pending phonabets then completed syllable",
                b1 && b2 && b3 && !b4 && !engine.IsComposing);

            // Prefix selection: ㄋㄧˇ ㄏㄠˇ ㄇㄚ˙ -> select 你好 leaves ㄇㄚ˙
            engine.InputPhonabet('ㄋ'); engine.InputPhonabet('ㄧ'); engine.InputPhonabet('ˇ');
            engine.InputPhonabet('ㄏ'); engine.InputPhonabet('ㄠ'); engine.InputPhonabet('ˇ');
            engine.InputPhonabet('ㄇ'); engine.InputPhonabet('ㄚ'); engine.InputPhonabet('˙');
            var c6 = engine.GetCandidates();
            var nihao = c6.FirstOrDefault(c => c.Text == "你好");
            string picked = nihao.Text != null ? engine.SelectCandidate(nihao) : "";
            yield return ("zhuyin partial prefix candidate selection preserves remainder",
                picked == "你好" && engine.ReadingCount == 1);
            engine.Clear();

            // Continuous punctuation without forced commit + Backspace across punctuation
            TypeWord(engine, "ㄋㄧˇ", "ㄏㄠˇ");
            engine.InputPunctuation('，');
            TypeWord(engine, "ㄐㄧㄣ", "ㄊㄧㄢ", "ㄏㄣˇ", "ㄏㄠˇ");
            bool previewOk = engine.IsComposing && engine.GetCompositionPreview() == "你好，今天很好";
            bool bsOk = engine.Backspace() && engine.Backspace() && engine.Backspace() && engine.Backspace() && engine.Backspace();
            // After popping ㄏㄠˇ, ㄏㄣˇ, ㄊㄧㄢ, ㄐㄧㄣ, and ，, only ㄋㄧˇ ㄏㄠˇ remain
            bool afterBsOk = engine.ReadingCount == 2 && engine.GetCompositionPreview() == "你好";
            engine.InputPunctuation('，');
            TypeWord(engine, "ㄐㄧㄣ", "ㄊㄧㄢ", "ㄏㄣˇ", "ㄏㄠˇ");
            yield return ("zhuyin continuous punctuation keeps composing, supports backspace across punctuation, and commits",
                previewOk && bsOk && afterBsOk && engine.CommitAll() == "你好，今天很好");

            // Auto-advance 1st-tone syllable when next initial begins
            engine.InputPhonabet('ㄋ');
            engine.InputPhonabet('ㄧ');
            engine.InputPhonabet('ㄏ');
            engine.InputPhonabet('ㄠ');
            engine.InputPhonabet('ˇ');
            yield return ("zhuyin auto-advances previous syllable when new initial begins",
                engine.ReadingCount == 2);
            engine.Clear();

            // Left-context disambiguation after commit within same clause: 台北 + ㄕˋ -> 市 (not 是); 我看 + ㄐㄧㄢˋ -> 見
            TypeWord(engine, "ㄊㄞˊ", "ㄅㄟˇ");
            string tp = engine.CommitAll();
            TypeWord(engine, "ㄕˋ");
            var shiCands = engine.GetCandidates();
            string shiOut = engine.CommitAll();
            engine.Clear();
            TypeWord(engine, "ㄨㄛˇ", "ㄎㄢˋ");
            string wk = engine.CommitAll();
            TypeWord(engine, "ㄐㄧㄢˋ");
            var jianCands = engine.GetCandidates();
            yield return ("zhuyin left-context disambiguates 市 after 台北 and 見 after 我看",
                tp == "台北" && shiCands.Count > 0 && shiCands[0].Text == "市" && shiOut == "市" &&
                wk == "我看" && jianCands.Count > 0 && jianCands[0].Text == "見");
            engine.Clear();

            // Terminal punctuation resets ClauseContext so next syllable reverts to global default
            TypeWord(engine, "ㄊㄞˊ", "ㄅㄟˇ");
            engine.CommitAll();
            engine.NotifyExternalText("。");
            bool ctxCleared = engine.ClauseContext == "";
            TypeWord(engine, "ㄕˋ");
            var afterTerm = engine.GetCandidates();
            yield return ("zhuyin terminal punctuation resets clause context",
                ctxCleared && afterTerm.Count > 0 && afterTerm[0].Text == "是");
            engine.Clear();

            // PopClauseContextChar tracks single-char backspace after commit
            TypeWord(engine, "ㄊㄞˊ", "ㄅㄟˇ");
            engine.CommitAll();
            engine.PopClauseContextChar();
            yield return ("zhuyin PopClauseContextChar trims trailing character",
                engine.ClauseContext == "台");
            engine.Clear();

            // Bidirectional / right-context disambiguation within a clause: ㄓㄜˋ ㄐㄧㄢˋ ㄕˋ -> 這件事, and ㄐㄧㄢˋ ㄕˋ ranks 件 before 建/健
            TypeWord(engine, "ㄓㄜˋ", "ㄐㄧㄢˋ", "ㄕˋ");
            string zjs = engine.CommitAll();
            engine.Clear();
            TypeWord(engine, "ㄐㄧㄢˋ", "ㄕˋ");
            var singleJian = engine.GetCandidates().Where(c => c.ReadingCount == 1).Select(c => c.Text).ToList();
            int idxJian = singleJian.IndexOf("件");
            int idxBuild = singleJian.IndexOf("建");
            int idxHealth = singleJian.IndexOf("健");
            yield return ("zhuyin right-context ranks 件 ahead of 建/健 before ㄕˋ and commits 這件事",
                zjs == "這件事" && idxJian >= 0 &&
                (idxBuild < 0 || idxJian < idxBuild) &&
                (idxHealth < 0 || idxJian < idxHealth));
            engine.Clear();

            // Cross-comma correlative context: 因為下雨， -> 所以
            TypeWord(engine, "ㄧㄣ", "ㄨㄟˋ", "ㄒㄧㄚˋ", "ㄩˇ");
            engine.InputPunctuation('，');
            string beforeComma = engine.CommitAll();
            TypeWord(engine, "ㄙㄨㄛˇ", "ㄧˇ");
            var corrCands = engine.GetCandidates();
            yield return ("zhuyin cross-comma correlative boosts 所以 after 因為下雨，",
                beforeComma == "因為下雨，" && corrCands.Count > 0 && corrCands[0].Text == "所以");
            engine.Clear();

            // Live partial prediction anywhere in clause (even after comma)
            TypeWord(engine, "ㄋㄧˇ", "ㄏㄠˇ");
            engine.InputPunctuation('，');
            TypeWord(engine, "ㄊㄞˊ", "ㄅㄟˇ");
            engine.InputPhonabet('ㄕ');
            var commaPartial = engine.GetCandidates();
            yield return ("zhuyin live partial prediction works after comma (你好，台北市)",
                commaPartial.Any(c => c.Text == "你好，台北市" && c.ConsumesPending));
            engine.Clear();

            // Personal bigram context learning: promoting #2 candidate after 測試 does not alter global default when context cleared
            TypeWord(engine, "ㄐㄧ");
            var baseJi = engine.GetCandidates();
            string origTop = baseJi[0].Text;
            var jiAltItem = baseJi.First(c => c.ReadingCount == 1 && c.Text != origTop);
            string altText = jiAltItem.Text;
            engine.Clear();
            TypeWord(engine, "ㄘㄜˋ", "ㄕˋ");
            engine.CommitAll();
            TypeWord(engine, "ㄐㄧ");
            var pickTarget = engine.GetCandidates().First(c => c.Text == altText);
            engine.SelectCandidate(pickTarget);
            engine.Clear();
            TypeWord(engine, "ㄘㄜˋ", "ㄕˋ");
            engine.CommitAll();
            TypeWord(engine, "ㄐㄧ");
            string promotedWithCtx = engine.GetCandidates()[0].Text;
            engine.Clear();
            TypeWord(engine, "ㄐㄧ");
            string unpromotedNoCtx = engine.GetCandidates()[0].Text;
            yield return ("zhuyin personal bigram learning promotes candidate only under learned left context",
                promotedWithCtx == altText && unpromotedNoCtx == origTop);
            engine.Clear();
        }

        static IEnumerable<(string Name, bool Passed)> RunSettingsAndLiftChecks()
        {
            var fresh = new TabletSettings();
            yield return ("settings default disables AutoHideOnOutsideTap and SimplifiedChinese",
                !fresh.AutoHideOnOutsideTap && !fresh.SimplifiedChinese);

            var legacy = System.Text.Json.JsonSerializer.Deserialize<TabletSettings>("{\"AutoHideOnOutsideTap\":true}");
            bool legacyMigrated = legacy != null && legacy.MigrateIfNeeded();
            yield return ("settings migration v1->v2 clears AutoHideOnOutsideTap",
                legacyMigrated && !legacy.AutoHideOnOutsideTap && legacy.SettingsVersion == 2);

            var v2UserPref = System.Text.Json.JsonSerializer.Deserialize<TabletSettings>("{\"SettingsVersion\":2,\"AutoHideOnOutsideTap\":true}");
            bool v2Migrated = v2UserPref != null && v2UserPref.MigrateIfNeeded();
            yield return ("settings migration leaves explicit v2 AutoHideOnOutsideTap untouched",
                !v2Migrated && v2UserPref.AutoHideOnOutsideTap && v2UserPref.SettingsVersion == 2);

            var s = new TabletSettings
            {
                LandscapeHeightRatio = 0.99f,
                PortraitHeightRatio = 0.01f,
                PortraitSplitWidthRatio = 0.1f,
                TopBarHeightDp = 999,
                KeyGapDp = 0,
                KeyRadiusDp = 99,
                KeyFontScale = 2.0f,
                BottomInsetDp = -5,
                HoldDelayMs = 150,
                DockBottomMode = "invalid"
            };
            s.Normalize();
            yield return ("settings Normalize clamps layout bounds",
                Math.Abs(s.LandscapeHeightRatio - 0.55f) < 0.001f &&
                Math.Abs(s.PortraitHeightRatio - 0.24f) < 0.001f &&
                Math.Abs(s.PortraitSplitWidthRatio - 0.38f) < 0.001f &&
                s.TopBarHeightDp == 76 && s.KeyGapDp == 2 && s.KeyRadiusDp == 16 &&
                Math.Abs(s.KeyFontScale - 1.60f) < 0.001f && s.BottomInsetDp == 0 &&
                s.HoldDelayMs == 300 &&
                s.DockBottomMode == "auto");

            s.DockBottomMode = "screen";
            s.HoldDelayMs = 800;
            s.ResetLayoutDefaults();
            yield return ("settings ResetLayoutDefaults restores defaults",
                Math.Abs(s.LandscapeHeightRatio - 0.40f) < 0.001f &&
                Math.Abs(s.PortraitHeightRatio - 0.34f) < 0.001f &&
                Math.Abs(s.PortraitSplitWidthRatio - 0.465f) < 0.001f &&
                s.TopBarHeightDp == 56 && s.KeyGapDp == 6 && s.KeyRadiusDp == 8 &&
                Math.Abs(s.KeyFontScale - 1.0f) < 0.001f && s.BottomInsetDp == 0 &&
                s.HoldDelayMs == 520 &&
                s.DockBottomMode == "auto");

            var mon = new Rectangle(0, 0, 1920, 1280);
            var staleWa = new Rectangle(0, 0, 1920, 1208);
            var desktopTb = new Rectangle(0, 1208, 1920, 72);
            var collapsedTb = new Rectangle(0, 1256, 1920, 24);

            var dockTabletCollapse = WindowLiftManager.ResolveDockArea(mon, staleWa, desktopTb, true, false, true, true, 1.5f, "auto");
            yield return ("dock auto snaps flush to screen bottom when tablet taskbar collapsing is enabled",
                dockTabletCollapse.Bottom == 1280);

            var dockAutoHide = WindowLiftManager.ResolveDockArea(mon, staleWa, desktopTb, true, true, false, false, 1.5f, "auto");
            yield return ("dock auto snaps flush to screen bottom when taskbar auto-hide is enabled",
                dockAutoHide.Bottom == 1280);

            var dockCollapsedHeight = WindowLiftManager.ResolveDockArea(mon, staleWa, collapsedTb, true, false, true, false, 1.5f, "auto");
            yield return ("dock auto snaps flush to screen bottom when tablet taskbar height is collapsed",
                dockCollapsedHeight.Bottom == 1280);

            var dockDesktop = WindowLiftManager.ResolveDockArea(mon, staleWa, desktopTb, true, false, false, true, 1.5f, "auto");
            yield return ("dock auto sits flush above visible desktop taskbar in laptop mode",
                dockDesktop.Bottom == 1208);

            var dockScreen = WindowLiftManager.ResolveDockArea(mon, staleWa, desktopTb, true, false, false, false, 1.5f, "screen");
            yield return ("dock screen override snaps to monitor bottom", dockScreen.Bottom == 1280);

            var dockWork = WindowLiftManager.ResolveDockArea(mon, staleWa, collapsedTb, true, true, true, true, 1.5f, "workarea");
            yield return ("dock workarea override stays at work area bottom", dockWork.Bottom == 1208);

            yield return ("system search/taskbar target matcher identifies search and taskbar hosts",
                WindowLiftManager.IsSystemSearchOrTaskbarTarget("SearchHost", "Windows.UI.Core.CoreWindow") &&
                WindowLiftManager.IsSystemSearchOrTaskbarTarget("SearchHost.exe", "ApplicationFrameWindow") &&
                WindowLiftManager.IsSystemSearchOrTaskbarTarget("SearchApp", "") &&
                WindowLiftManager.IsSystemSearchOrTaskbarTarget("StartMenuExperienceHost", "") &&
                WindowLiftManager.IsSystemSearchOrTaskbarTarget("ShellExperienceHost", "") &&
                WindowLiftManager.IsSystemSearchOrTaskbarTarget("explorer", "Shell_TrayWnd") &&
                WindowLiftManager.IsSystemSearchOrTaskbarTarget("explorer", "Shell_SecondaryTrayWnd") &&
                !WindowLiftManager.IsSystemSearchOrTaskbarTarget("msedge", "Chrome_WidgetWin_1") &&
                !WindowLiftManager.IsSystemSearchOrTaskbarTarget("notepad", "Notepad") &&
                !WindowLiftManager.IsSystemSearchOrTaskbarTarget("explorer", "CabinetWClass"));

            var dockSearchCollapsed = WindowLiftManager.ResolveDockArea(
                mon, staleWa, collapsedTb, true, true, true, true, 1.5f, "auto", forceAboveTaskbar: true);
            yield return ("dock forceAboveTaskbar lifts keyboard above expanded taskbar even in collapsed tablet mode",
                dockSearchCollapsed.Bottom <= 1280 - 78);

            var tallTb = new Rectangle(0, 1184, 1920, 96);
            var dockSearchScreen = WindowLiftManager.ResolveDockArea(
                mon, staleWa, tallTb, true, false, false, false, 1.5f, "screen", forceAboveTaskbar: true);
            yield return ("dock forceAboveTaskbar overrides screen mode and clears taller taskbar",
                dockSearchScreen.Bottom == 1184);

            var work = new Rectangle(0, 0, 1920, 1200);
            int kbTop = 720;

            var original = new Rectangle(100, 100, 800, 900);
            var requested = new Rectangle(100, 100, 800, 500);
            var actual = new Rectangle(100, 100, 800, 520);
            var placement = WindowLiftManager.LiftPlacement.Record(null, original, true, actual);
            yield return ("Lift restores only observed bounds and preserves user moves/resizes",
                placement is { } stored && stored.Original == original && stored.CanRestore(actual) &&
                !stored.CanRestore(requested) && !stored.CanRestore(new Rectangle(120, 100, 800, 520)) &&
                !stored.CanRestore(new Rectangle(100, 100, 850, 520)));
            yield return ("Failed and no-op lifts do not create a restore record",
                WindowLiftManager.LiftPlacement.Record(null, original, false, requested) == null &&
                WindowLiftManager.LiftPlacement.Record(null, original, true, original) == null &&
                WindowLiftManager.LiftPlacement.Record(null, original, true, null) == null);
            yield return ("Repeated successful lifts retain original bounds; later failure preserves last placement",
                WindowLiftManager.LiftPlacement.Record(placement, actual, true, requested) is { } second &&
                second.Original == original && second.CanRestore(requested) &&
                WindowLiftManager.LiftPlacement.Record(placement, actual, false, requested) == placement);

            var above = WindowLiftManager.ComputeLiftedRect(new Rectangle(100, 100, 800, 500), work, kbTop, true);
            yield return ("window lift leaves non-overlapping window unchanged", above == new Rectangle(100, 100, 800, 500));

            var resizable = WindowLiftManager.ComputeLiftedRect(new Rectangle(100, 100, 800, 900), work, kbTop, true);
            yield return ("window lift trims bottom edge of resizable window to keyboardTop",
                resizable == new Rectangle(100, 100, 800, 620));

            var fixedDlg = WindowLiftManager.ComputeLiftedRect(new Rectangle(100, 400, 500, 450), work, kbTop, false);
            yield return ("window lift shifts fixed-size dialog upward above keyboardTop",
                fixedDlg == new Rectangle(100, 270, 500, 450));

            var tallFixed = WindowLiftManager.ComputeLiftedRect(new Rectangle(100, 100, 500, 800), work, kbTop, false);
            yield return ("window lift clamps upward shift at workArea top",
                tallFixed == new Rectangle(100, 0, 500, 800));

            var tallResizable = WindowLiftManager.ComputeLiftedRect(new Rectangle(100, 600, 500, 900), work, kbTop, true);
            yield return ("window lift clamps tall resizable window inside top..keyboardTop",
                tallResizable == new Rectangle(100, 0, 500, 720));

            using var customizer = new LayoutCustomizerForm(s, () => { }, (_, _) => { });
            customizer.PositionTopCenter(work);
            customizer.SyncFromSettings();
            yield return ("LayoutCustomizerForm initializes, positions top-center, and syncs cleanly",
                customizer.Location.Y == 16 && customizer.Location.X > 0);
        }

        static bool CheckLatestProbe()
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var old = new object();
            var superseded = new object();
            var latest = new object();
            object current = old;
            var processed = new List<object>();
            var applied = new List<object>();
            var queue = new TouchInvocation.LatestProbe<object>(async request =>
            {
                processed.Add(request);
                if (ReferenceEquals(request, old))
                {
                    started.SetResult();
                    await resume.Task.ConfigureAwait(false);
                }
                if (ReferenceEquals(request, Volatile.Read(ref current)))
                    applied.Add(request);
            });

            var drained = queue.Enqueue(old);
            try
            {
                if (!started.Task.Wait(TimeSpan.FromSeconds(5))) return false;
                Volatile.Write(ref current, superseded);
                queue.Enqueue(superseded);
                Volatile.Write(ref current, latest);
                queue.Enqueue(latest);
            }
            finally { resume.TrySetResult(); }
            return drained.Wait(TimeSpan.FromSeconds(5)) &&
                processed.SequenceEqual(new[] { old, latest }) &&
                applied.SequenceEqual(new[] { latest });
        }

        static IEnumerable<(string Name, bool Passed)> RunTouchInvocationChecks()
        {
            yield return ("TouchInvocation HID struct sizes match Windows SDK ABI",
                TouchInvocation.VerifyHidStructSizes());

            foreach (int duration in new[] { 40, 120, 250, 400, 600, 601, 700 })
            {
                var tap = new TouchInvocation.TouchGestureTracker();
                tap.ProcessFrame(true, .5, .5, 1, 2000);
                tap.ProcessFrame(true, .5, .5, 1, 2000 + duration - 1);
                bool beforeRelease = tap.HasCompletedHold(2000 + duration - 1);
                var release = tap.ProcessFrame(false, .5, .5, 0, 2000 + duration);
                bool accepted = duration is >= 0 and <= 600;
                yield return ($"{duration} ms stationary touch only becomes eligible on a qualifying release",
                    !beforeRelease && (release == TouchInvocation.TouchGestureEvent.QualifiedRelease) == accepted &&
                    tap.HasCompletedHold(2000 + duration + 1) == accepted &&
                    !tap.HasCompletedHold(3000 + duration));
            }

            var swiped = new TouchInvocation.TouchGestureTracker();
            swiped.ProcessFrame(true, .5, .5, 1, 3000);
            swiped.ProcessFrame(true, .5, .5, 1, 3300);
            bool beforeDrag = swiped.HasCompletedHold(3300);
            var drag = swiped.ProcessFrame(true, .56, .5, 1, 3310);
            swiped.ProcessFrame(true, .5, .5, 1, 3330);
            var dragRelease = swiped.ProcessFrame(false, .5, .5, 0, 3390);
            yield return ("A 300 ms pause followed by a drag and return stays ineligible",
                !beforeDrag && drag == TouchInvocation.TouchGestureEvent.BecameSwipe &&
                dragRelease == TouchInvocation.TouchGestureEvent.SwipeEnd && !swiped.HasCompletedHold(3391));

            var multi = new TouchInvocation.TouchGestureTracker();
            multi.ProcessFrame(true, .5, .5, 1, 4000);
            multi.ProcessFrame(true, .5, .5, 2, 4250);
            multi.ProcessFrame(true, .5, .5, 1, 4300);
            var multiRelease = multi.ProcessFrame(false, .5, .5, 0, 4380);
            yield return ("A second finger invalidates the whole gesture",
                multiRelease == TouchInvocation.TouchGestureEvent.SwipeEnd && !multi.HasCompletedHold(4381));

            yield return ("A pending UIA probe is replaced by the newest completed hold",
                CheckLatestProbe());

            yield return ("TouchInvocation accepts enabled focusable Edit and rejects read-only Edit",
                TouchInvocation.IsEditableControl(ControlType.Edit, true, true, null, null) &&
                !TouchInvocation.IsEditableControl(ControlType.Edit, true, true, true, null) &&
                !TouchInvocation.IsEditableControl(ControlType.Edit, true, true, null, true) &&
                !TouchInvocation.IsEditableControl(ControlType.Edit, false, true, false, false));

            yield return ("TouchInvocation distinguishes Win11 Notepad RichEditDocument from browser webpage Document",
                !TouchInvocation.IsEditableControl(ControlType.Document, true, true, null, null, "Chrome_RenderWidgetHostHWND") &&
                !TouchInvocation.IsEditableControl(ControlType.Document, true, true, null, true) &&
                TouchInvocation.IsEditableControl(ControlType.Document, true, true, null, false) &&
                TouchInvocation.IsEditableControl(ControlType.Document, true, true, null, null, "RichEditD2DPT"));

            yield return ("TouchInvocation accepts editable ComboBox and rejects non-input ValuePattern controls",
                TouchInvocation.IsEditableControl(ControlType.ComboBox, true, true, false, null) &&
                !TouchInvocation.IsEditableControl(ControlType.ComboBox, true, true, null, null) &&
                !TouchInvocation.IsEditableControl(ControlType.ComboBox, true, true, true, null) &&
                !TouchInvocation.IsEditableControl(ControlType.Button, true, true, false, null) &&
                !TouchInvocation.IsEditableControl(ControlType.Slider, true, true, false, null) &&
                !TouchInvocation.IsEditableControl(ControlType.ListItem, true, true, false, null));

            yield return ("TouchInvocation flags buttons/links/tabs/scrollbars/lists as non-input hits",
                TouchInvocation.IsNonInputHitControl(ControlType.Button) &&
                TouchInvocation.IsNonInputHitControl(ControlType.Hyperlink) &&
                TouchInvocation.IsNonInputHitControl(ControlType.TabItem) &&
                TouchInvocation.IsNonInputHitControl(ControlType.ScrollBar) &&
                TouchInvocation.IsNonInputHitControl(ControlType.ListItem) &&
                !TouchInvocation.IsNonInputHitControl(ControlType.Edit) &&
                !TouchInvocation.IsNonInputHitControl(ControlType.Document) &&
                !TouchInvocation.IsNonInputHitControl(ControlType.Text));

            var dpiBounds = new Rectangle(0, 0, 1201, 1801);
            var (x, y) = TouchInvocation.CalibrateDrift(dpiBounds, ScreenOrientation.Angle90, 144);
            yield return ("Touch tolerance converts 24 DIP to 36 px and swaps rotated axes",
                x == 36.0 / 1800 && y == 36.0 / 1200);

            var canceled = new TouchInvocation.TouchGestureTracker();
            canceled.ProcessFrame(true, .5, .5, 1, 5000);
            canceled.InvalidateContact();
            canceled.ProcessFrame(true, .5, .5, 1, 5250);
            canceled.ProcessFrame(false, .5, .5, 0, 5350);
            yield return ("An invalidated contact cannot restart until every finger releases",
                !canceled.HasCompletedHold(5351));

            // 6. HID normalized coordinates map accurately to screen pixels in all 4 orientations
            var bounds = new Rectangle(0, 0, 1920, 1280);
            var p0 = TouchInvocation.HidNormToScreenPoint(0.25, 0.50, bounds, ScreenOrientation.Angle0);
            var p90 = TouchInvocation.HidNormToScreenPoint(0.25, 0.50, bounds, ScreenOrientation.Angle90);
            var p180 = TouchInvocation.HidNormToScreenPoint(0.25, 0.50, bounds, ScreenOrientation.Angle180);
            var p270 = TouchInvocation.HidNormToScreenPoint(0.25, 0.50, bounds, ScreenOrientation.Angle270);
            yield return ("TouchInvocation HidNormToScreenPoint handles 0/90/180/270 rotations",
                p0.X == (int)Math.Round(0.25 * 1919) && p0.Y == (int)Math.Round(0.50 * 1279) &&
                p90.X == (int)Math.Round(0.50 * 1919) && p90.Y == (int)Math.Round(0.75 * 1279) &&
                p180.X == (int)Math.Round(0.75 * 1919) && p180.Y == (int)Math.Round(0.50 * 1279) &&
                p270.X == (int)Math.Round(0.50 * 1919) && p270.Y == (int)Math.Round(0.25 * 1279));

            // 7. SuppressAfterHide clears focus eligibility, blocks taps during 800ms lockout, then allows brand-new tap
            var hTracker = new TouchInvocation.TouchGestureTracker();
            hTracker.ProcessFrame(true, 0.50, 0.50, 1, 5700);
            hTracker.ProcessFrame(false, 0.50, 0.50, 1, 6060);
            bool eligibleBeforeHide = hTracker.HasCompletedHold(6080);
            hTracker.SuppressAfterHide(6100);
            bool lockedRightAfterHide = hTracker.IsInHideLockout(6200) && !hTracker.HasCompletedHold(6200);
            var suppressedEv = hTracker.ProcessFrame(true, 0.50, 0.50, 1, 6300);
            var suppressedLift = hTracker.ProcessFrame(false, 0.50, 0.50, 1, 6350);
            bool stillLockedAt6750 = hTracker.IsInHideLockout(6750) && !hTracker.HasCompletedHold(6750);
            var afterDown = hTracker.ProcessFrame(true, 0.50, 0.50, 1, 6950);
            var afterUp = hTracker.ProcessFrame(false, 0.50, 0.50, 1, 7250);
            bool unlockedAfterTap = afterDown == TouchInvocation.TouchGestureEvent.TouchDown &&
                                    afterUp == TouchInvocation.TouchGestureEvent.QualifiedRelease &&
                                    hTracker.HasCompletedHold(7251);
            yield return ("TouchInvocation SuppressAfterHide blocks bounce-back during 800ms lockout then accepts new tap",
                eligibleBeforeHide && lockedRightAfterHide &&
                suppressedEv == TouchInvocation.TouchGestureEvent.None &&
                suppressedLift == TouchInvocation.TouchGestureEvent.None &&
                stillLockedAt6750 && unlockedAfterTap);

            // 8. contenteditable Group/Custom with editable TextPattern works, while Button or read-only Group does not
            yield return ("TouchInvocation accepts contenteditable Group/Custom TextPattern and rejects Button/read-only Group",
                TouchInvocation.IsEditableControl(ControlType.Group, true, true, null, false) &&
                TouchInvocation.IsEditableControl(ControlType.Custom, true, true, null, false) &&
                !TouchInvocation.IsEditableControl(ControlType.Group, true, true, null, null) &&
                !TouchInvocation.IsEditableControl(ControlType.Group, true, true, null, true) &&
                !TouchInvocation.IsEditableControl(ControlType.Button, true, true, null, false));

            // 9. SafeRectContains never throws on Rect.Empty and handles inflated margins
            var sampleRect = new System.Windows.Rect(100, 100, 200, 40);
            yield return ("TouchInvocation SafeRectContains guards Rect.Empty and checks inflated bounds",
                !TouchInvocation.SafeRectContains(System.Windows.Rect.Empty, new System.Windows.Point(150, 120), 64) &&
                TouchInvocation.SafeRectContains(sampleRect, new System.Windows.Point(50, 120), 64) &&
                !TouchInvocation.SafeRectContains(sampleRect, new System.Windows.Point(10, 120), 64));


            yield return ("Markdown editor is writable but preview is not",
                TouchInvocation.IsEditableControl(ControlType.Group, true, true, null, false) &&
                !TouchInvocation.IsEditableControl(ControlType.Document, true, true, null, true) &&
                !TouchInvocation.IsEditableControl(ControlType.Group, true, true, null, true));

            // 11. Edit control with explicit IsReadOnly=false works even if IsKeyboardFocusable is transiently false
            yield return ("TouchInvocation accepts Edit when enabled & IsReadOnly=false even if focusable lags",
                TouchInvocation.IsEditableControl(ControlType.Edit, true, false, false, null) &&
                !TouchInvocation.IsEditableControl(ControlType.Edit, false, false, false, null) &&
                !TouchInvocation.IsEditableControl(ControlType.Edit, true, false, true, null));

            // 12. HID lift-off allows residual contact count (rawCount <= slotCount) when activeTips reaches 0
            yield return ("TouchInvocation ShouldEmitHidLift accepts Surface lift-off residual ContactCount",
                TouchInvocation.ShouldEmitHidLift(0, 0, 5) &&
                TouchInvocation.ShouldEmitHidLift(0, 1, 5) &&
                TouchInvocation.ShouldEmitHidLift(0, 1, 1) &&
                !TouchInvocation.ShouldEmitHidLift(0, 6, 5) &&
                !TouchInvocation.ShouldEmitHidLift(1, 1, 5));

            // 13. Foreground change to the tapped window does not invalidate tap, while unrelated window switches do
            var tappedWinRect = new Rectangle(100, 100, 600, 400);
            yield return ("TouchInvocation ShouldInvalidateOnForegroundChange preserves cross-window taps",
                !TouchInvocation.ShouldInvalidateOnForegroundChange(true, new Rectangle(900, 100, 200, 200), new Point(250, 250)) &&
                !TouchInvocation.ShouldInvalidateOnForegroundChange(false, tappedWinRect, new Point(250, 250)) &&
                TouchInvocation.ShouldInvalidateOnForegroundChange(false, new Rectangle(900, 100, 200, 200), new Point(250, 250)));

            // 14. RecordPromotedTap succeeds when idle, rejects active HID contact and hide lockout, and resumes after lockout
            var promo = new TouchInvocation.TouchGestureTracker();
            bool promoIdleOk = promo.RecordPromotedTap(10000) && promo.HasCompletedHold(10010);
            promo.ProcessFrame(true, 0.5, 0.5, 1, 11000);
            bool promoBlockedActive = !promo.RecordPromotedTap(11050);
            promo.ProcessFrame(false, 0.5, 0.5, 0, 11100);
            promo.SuppressAfterHide(12000);
            bool promoBlockedLockout = !promo.RecordPromotedTap(12200) && !promo.HasCompletedHold(12210);
            bool promoAfterLockout = promo.RecordPromotedTap(12900) && promo.HasCompletedHold(12910);
            yield return ("TouchInvocation RecordPromotedTap respects active HID contact and 800ms lockout",
                promoIdleOk && promoBlockedActive && promoBlockedLockout && promoAfterLockout);
        }

        static List<(string Name, bool Passed)> RunPaneSmoke(TextWriter output)
        {
            var results = new List<(string Name, bool Passed)>();
            var pressed = new List<string>();
            var flicked = new List<char>();
            var topTapped = new List<(string Action, int CandIdx)>();
            var popupFlickStates = new List<bool>();
            int wordDeletes = 0;
            int cursorSteps = 0;

            using var popup = new KeyPopupForm();
            using var left = new KeyboardPane(
                onKeyPress: k => pressed.Add(!string.IsNullOrEmpty(k.Text) ? k.Text : !string.IsNullOrEmpty(k.Action) ? k.Action : k.Label),
                onKeyFlick: k => flicked.Add(k.FlickChar),
                onTopBarPress: (item, _, _) => topTapped.Add((item.Action, item.CandidateIndex)),
                onWordDelete: () => wordDeletes++,
                onCursorStep: d => cursorSteps += d,
                showPopup: (pane, rect, k, flick) =>
                {
                    popupFlickStates.Add(flick);
                    popup.ShowKey(pane, rect, k.Label, k.FlickChar != '\0' ? k.FlickChar.ToString() : "", flick, false);
                },
                hidePopup: popup.HidePopup);

            using var right = new KeyboardPane(
                onKeyPress: k => pressed.Add(!string.IsNullOrEmpty(k.Text) ? k.Text : k.Label));

            IntPtr beforeFg = Native.Foreground;

            float dpi = left.DeviceDpi / 96f;
            left.Bounds = new Rectangle(40, 120, (int)(420 * dpi), (int)(140 * dpi));
            right.Bounds = new Rectangle((int)(500 * dpi), 120, (int)(160 * dpi), (int)(100 * dpi));

            var leftRow = new[]
            {
                new TabletKey("a", Literal: 'a', FlickChar: '1', SubLabel: "1"),
                new TabletKey("English", VirtualKey: VK.Space, Action: "space", Role: KeyRole.Space),
                new TabletKey("⌫", VirtualKey: VK.Back, Action: "backspace", Role: KeyRole.Secondary)
            };
            var leftTop = new[] { new TopBarItem("你好", "cand", CandidateIndex: 0, IsPrimary: true) };
            left.SetContent(new[] { leftRow }, leftTop, false, false, false);
            right.SetContent(new[] { new[] { new TabletKey("😀", Text: "😀") } }, Array.Empty<TopBarItem>(), false, false, false);

            left.Show();
            right.Show();
            popup.ShowKey(left, new Rectangle(10, (int)(60 * dpi), (int)(60 * dpi), (int)(48 * dpi)), "a", "1", false, false);
            Application.DoEvents();

            bool noActivate = new[] { left.Handle, right.Handle, popup.Handle }.All(h =>
            {
                int ex = GetWindowLong(h, -20);
                return (ex & Native.WS_EX_NOACTIVATE) != 0 && (ex & Native.WS_EX_TOPMOST) != 0;
            });
            bool maNoActivate = SendMessage(left.Handle, WM_MOUSEACTIVATE, left.Handle, IntPtr.Zero) == (IntPtr)3;
            bool fgPreserved = Native.Foreground == beforeFg;
            results.Add(("panes and KeyPopupForm have WS_EX_NOACTIVATE/TOPMOST, MA_NOACTIVATE, preserve foreground",
                noActivate && maNoActivate && fgPreserved));
            popup.HidePopup();

            int topBarH = Math.Clamp((int)(56 * dpi), 32, 110);
            int bodyTop = topBarH + Math.Max(3, (int)(4 * dpi));
            int padY = Math.Max(4, (int)(6 * dpi));
            int keyCenterY = bodyTop + (left.Height - bodyTop - padY) / 2;

            // 1. Tap 'a'
            int aX = left.Width / 6;
            Tap(left, aX, keyCenterY);
            results.Add(("pane tap 'a' delivers key press", pressed.SequenceEqual(new[] { "a" })));
            pressed.Clear();

            // 2. Flick 'a' down -> '1' and popup receives flick=true
            popupFlickStates.Clear();
            int flickY1 = bodyTop + (int)(10 * dpi);
            int flickY2 = flickY1 + (int)(28 * dpi);
            SendMessage(left.Handle, WM_LBUTTONDOWN, (IntPtr)1, LP(aX, flickY1));
            SendMessage(left.Handle, WM_MOUSEMOVE, (IntPtr)1, LP(aX, flickY2));
            SendMessage(left.Handle, WM_LBUTTONUP, IntPtr.Zero, LP(aX, flickY2));
            results.Add(("pane flick down delivers flick char '1' and updates popup",
                flicked.SequenceEqual(new[] { '1' }) && pressed.Count == 0 && popupFlickStates.Contains(true)));

            // 3. Spacebar swipe right -> cursor steps, no space emitted
            int spX = left.Width / 2;
            SendMessage(left.Handle, WM_LBUTTONDOWN, (IntPtr)1, LP(spX, keyCenterY));
            SendMessage(left.Handle, WM_MOUSEMOVE, (IntPtr)1, LP(spX + (int)(24 * dpi), keyCenterY));
            SendMessage(left.Handle, WM_MOUSEMOVE, (IntPtr)1, LP(spX + (int)(46 * dpi), keyCenterY));
            SendMessage(left.Handle, WM_LBUTTONUP, IntPtr.Zero, LP(spX + (int)(46 * dpi), keyCenterY));
            results.Add(("pane spacebar horizontal swipe steps cursor without typing space",
                cursorSteps > 0 && !pressed.Contains("space")));

            // 4. Backspace swipe left -> word delete, no single backspace emitted
            int bkX = (left.Width * 5) / 6;
            SendMessage(left.Handle, WM_LBUTTONDOWN, (IntPtr)1, LP(bkX, keyCenterY));
            SendMessage(left.Handle, WM_MOUSEMOVE, (IntPtr)1, LP(bkX - (int)(38 * dpi), keyCenterY));
            SendMessage(left.Handle, WM_LBUTTONUP, IntPtr.Zero, LP(bkX - (int)(38 * dpi), keyCenterY));
            results.Add(("pane backspace swipe left triggers word delete without single backspace",
                wordDeletes == 1 && !pressed.Contains("backspace")));

            // 5. Emoji tap on right pane
            Tap(right, right.Width / 2, right.Height / 2);
            results.Add(("right pane emoji tap delivers 😀", pressed.Contains("😀")));

            // 6. Top bar candidate tap
            int topY = Math.Max(3, (int)(5 * dpi)) + (topBarH - Math.Max(8, (int)(10 * dpi))) / 2;
            Tap(left, left.Width / 2, topY);
            results.Add(("top bar candidate pill tap delivers cand index 0",
                topTapped.Count == 1 && topTapped[0] == ("cand", 0)));

            // 7. UpdateTopBar preserves active touch contact (fast multi-finger typing never drops strokes)
            pressed.Clear();
            SendMessage(left.Handle, WM_LBUTTONDOWN, (IntPtr)1, LP(aX, keyCenterY));
            left.UpdateTopBar(new[] { new TopBarItem("今天", "cand", CandidateIndex: 0, IsPrimary: true) });
            SendMessage(left.Handle, WM_LBUTTONUP, IntPtr.Zero, LP(aX, keyCenterY));
            results.Add(("UpdateTopBar preserves active contact without dropping key press",
                pressed.SequenceEqual(new[] { "a" })));

            // 8. Zhuyin hold + left/right swipe with conservative hold threshold & drift disqualification
            var zyPressed = new List<string>();
            var heldChars = new List<char>();
            var holdSelections = new List<int>();
            using var zyPane = new KeyboardPane(
                onKeyPress: k => zyPressed.Add(k.Label),
                showPopup: (pane, rect, k, flick) => popup.ShowKey(pane, rect, k.Label, "", flick, false),
                hidePopup: popup.HidePopup,
                onKeyHoldChar: (_, ch) => heldChars.Add(ch),
                showHoldPopup: (pane, rect, k, sel) =>
                {
                    holdSelections.Add(sel);
                    popup.ShowHoldChoices(pane, rect, k.HoldLeftChar.ToString(), k.Label, k.HoldRightChar.ToString(), sel, false);
                })
            { Bounds = new Rectangle(40, 280, (int)(320 * dpi), (int)(110 * dpi)) };
            var wuTestKey = new TabletKey("ㄨ", SubLabel: "J", Literal: 'ㄨ', HoldLeftChar: 'J', HoldRightChar: 'j');
            zyPane.SetContent(new[] { new[] { wuTestKey } }, Array.Empty<TopBarItem>(), false, false, false, holdDelayMs: 300);
            zyPane.Show();
            Application.DoEvents();

            int wuX = zyPane.Width / 2;
            int wuY = zyPane.Height / 2;

            // 8a. Quick tap + small slide (< holdDelayMs) does not trigger hold
            SendMessage(zyPane.Handle, WM_LBUTTONDOWN, (IntPtr)1, LP(wuX, wuY));
            SendMessage(zyPane.Handle, WM_MOUSEMOVE, (IntPtr)1, LP(wuX - (int)(12 * dpi), wuY));
            SendMessage(zyPane.Handle, WM_LBUTTONUP, IntPtr.Zero, LP(wuX - (int)(12 * dpi), wuY));
            results.Add(("zhuyin quick tap does not trigger hold and outputs ㄨ",
                zyPressed.SequenceEqual(new[] { "ㄨ" }) && heldChars.Count == 0 && holdSelections.Count == 0));

            // 8b. Hold >= 360ms + swipe left -> 'J'
            zyPressed.Clear(); heldChars.Clear(); holdSelections.Clear();
            SendMessage(zyPane.Handle, WM_LBUTTONDOWN, (IntPtr)1, LP(wuX, wuY));
            PumpFor(380);
            SendMessage(zyPane.Handle, WM_MOUSEMOVE, (IntPtr)1, LP(wuX - (int)(30 * dpi), wuY));
            SendMessage(zyPane.Handle, WM_LBUTTONUP, IntPtr.Zero, LP(wuX - (int)(30 * dpi), wuY));
            results.Add(("zhuyin hold + swipe left outputs uppercase 'J' and updates popup",
                heldChars.SequenceEqual(new[] { 'J' }) && zyPressed.Count == 0 &&
                holdSelections.Contains(0) && holdSelections.Contains(-1)));

            // 8c. Hold >= 360ms + swipe right -> 'j'
            zyPressed.Clear(); heldChars.Clear(); holdSelections.Clear();
            SendMessage(zyPane.Handle, WM_LBUTTONDOWN, (IntPtr)1, LP(wuX, wuY));
            PumpFor(380);
            SendMessage(zyPane.Handle, WM_MOUSEMOVE, (IntPtr)1, LP(wuX + (int)(30 * dpi), wuY));
            SendMessage(zyPane.Handle, WM_LBUTTONUP, IntPtr.Zero, LP(wuX + (int)(30 * dpi), wuY));
            results.Add(("zhuyin hold + swipe right outputs lowercase 'j' and updates popup",
                heldChars.SequenceEqual(new[] { 'j' }) && zyPressed.Count == 0 &&
                holdSelections.Contains(0) && holdSelections.Contains(1)));

            // 8d. Hold >= 360ms + release at center -> still outputs 'ㄨ'
            zyPressed.Clear(); heldChars.Clear(); holdSelections.Clear();
            SendMessage(zyPane.Handle, WM_LBUTTONDOWN, (IntPtr)1, LP(wuX, wuY));
            PumpFor(380);
            SendMessage(zyPane.Handle, WM_LBUTTONUP, IntPtr.Zero, LP(wuX, wuY));
            results.Add(("zhuyin hold released at center falls back to ㄨ",
                zyPressed.SequenceEqual(new[] { "ㄨ" }) && heldChars.Count == 0 && holdSelections.Contains(0)));

            // 8e. Early drift (> 18dp) before hold threshold disqualifies hold
            zyPressed.Clear(); heldChars.Clear(); holdSelections.Clear();
            SendMessage(zyPane.Handle, WM_LBUTTONDOWN, (IntPtr)1, LP(wuX, wuY));
            SendMessage(zyPane.Handle, WM_MOUSEMOVE, (IntPtr)1, LP(wuX - (int)(24 * dpi), wuY));
            PumpFor(380);
            SendMessage(zyPane.Handle, WM_LBUTTONUP, IntPtr.Zero, LP(wuX - (int)(24 * dpi), wuY));
            results.Add(("early finger drift disqualifies zhuyin hold popup",
                holdSelections.Count == 0 && heldChars.Count == 0 && zyPressed.SequenceEqual(new[] { "ㄨ" })));

            return results;

            static void PumpFor(int ms)
            {
                long end = Environment.TickCount64 + ms;
                while (Environment.TickCount64 < end)
                {
                    Application.DoEvents();
                    Thread.Sleep(15);
                }
                Application.DoEvents();
            }

            static void Tap(Form pane, int x, int y)
            {
                var pt = LP(x, y);
                SendMessage(pane.Handle, WM_LBUTTONDOWN, (IntPtr)1, pt);
                SendMessage(pane.Handle, WM_LBUTTONUP, IntPtr.Zero, pt);
            }
        }

        static bool CheckDesktop(TextWriter output)
        {
            using var editor = new Form { Width = 380, Height = 150, Text = "SurfaceKeyboard test editor", StartPosition = FormStartPosition.CenterScreen, TopMost = true };
            using var field = new TextBox { Dock = DockStyle.Top };
            editor.Controls.Add(field);
            editor.Show();

            for (int i = 0; i < 20; i++)
            {
                SetForegroundWindow(editor.Handle);
                editor.Activate();
                field.Focus();
                Application.DoEvents();
                if (Native.Foreground == editor.Handle && field.Focused) break;
                Thread.Sleep(50);
            }
            if (Native.Foreground != editor.Handle || !field.Focused)
            {
                output.WriteLine("Test editor could not receive foreground focus.");
                return false;
            }

            float dpi = editor.DeviceDpi / 96f;
            using var popup = new KeyPopupForm();
            using var left = new KeyboardPane(
                onKeyPress: SendKey,
                onKeyFlick: SendFlick,
                showPopup: (pane, rect, k, flick) => popup.ShowKey(pane, rect, k.Label, k.FlickChar.ToString(), flick, false),
                hidePopup: popup.HidePopup)
            { Bounds = new Rectangle(40, 120, (int)(220 * dpi), (int)(92 * dpi)) };

            using var right = new KeyboardPane(onKeyPress: SendKey)
            { Bounds = new Rectangle((int)(280 * dpi), 120, (int)(220 * dpi), (int)(92 * dpi)) };

            left.SetContent(new[] { new[] { new TabletKey("a", Literal: 'a', FlickChar: '1', SubLabel: "1") } }, Array.Empty<TopBarItem>(), false, false, false);
            right.SetContent(new[] { new[] { new TabletKey("😀", Text: "😀") } }, Array.Empty<TopBarItem>(), false, false, false);
            left.Show();
            right.Show();
            Application.DoEvents();

            if (Native.Foreground != editor.Handle || !field.Focused)
            {
                output.WriteLine("Focus was lost when panes showed.");
                return false;
            }

            Click(left, (int)(60 * dpi), (int)(46 * dpi));
            DragDown(left, (int)(60 * dpi), (int)(16 * dpi), (int)(44 * dpi));
            Click(right, (int)(60 * dpi), (int)(46 * dpi));

            for (int i = 0; i < 20 && field.Text.Length < 4; i++)
            {
                Application.DoEvents();
                Thread.Sleep(15);
            }
            output.WriteLine($"Editor text='{field.Text}'; focused={field.Focused}; foreground={Native.Foreground == editor.Handle}.");
            return field.Text == "a1😀" && field.Focused && Native.Foreground == editor.Handle;

            void SendKey(TabletKey key)
            {
                if (Native.Foreground != editor.Handle || !field.Focused) return;
                string txt = !string.IsNullOrEmpty(key.Text) ? key.Text : key.Literal.ToString();
                SendText(txt);
            }

            void SendFlick(TabletKey key)
            {
                if (Native.Foreground != editor.Handle || !field.Focused) return;
                if (key.FlickChar != '\0') SendText(key.FlickChar.ToString());
            }

            void SendText(string txt)
            {
                var evs = new List<KeyEv>();
                foreach (char c in txt)
                {
                    evs.Add(new KeyEv { unicode = c });
                    evs.Add(new KeyEv { unicode = c, up = true });
                }
                Native.Send(evs.ToArray());
            }

            static void Click(Form pane, int x, int y)
            {
                var pt = LP(x, y);
                SendMessage(pane.Handle, WM_LBUTTONDOWN, (IntPtr)1, pt);
                SendMessage(pane.Handle, WM_LBUTTONUP, IntPtr.Zero, pt);
            }

            static void DragDown(Form pane, int x, int y1, int y2)
            {
                SendMessage(pane.Handle, WM_LBUTTONDOWN, (IntPtr)1, LP(x, y1));
                SendMessage(pane.Handle, WM_MOUSEMOVE, (IntPtr)1, LP(x, y2));
                SendMessage(pane.Handle, WM_LBUTTONUP, IntPtr.Zero, LP(x, y2));
            }
        }

        public static int RunAcceptance(TextWriter output)
        {
            TabletSettingsStore.Disabled = true;
            var results = new List<(string Name, bool Passed)>();
            var diagLines = new List<string>();

            using var host = new Form
            {
                Width = 520,
                Height = 420,
                Text = "SurfaceKeyboard Touch Acceptance",
                StartPosition = FormStartPosition.CenterScreen,
                TopMost = true
            };
            var inputBox = new TextBox { Left = 24, Top = 24, Width = 450, Text = "" };
            var richBox = new RichTextBox { Left = 24, Top = 72, Width = 450, Height = 85, Text = "" };
            var readOnlyBox = new TextBox { Left = 24, Top = 175, Width = 450, Height = 90, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Text = "ReadOnly article\r\nLine 2\r\nLine 3\r\nLine 4\r\nLine 5\r\nLine 6" };
            var btn = new Button { Left = 24, Top = 285, Width = 220, Height = 48, Text = "Action Button" };
            host.Controls.AddRange(new Control[] { inputBox, richBox, readOnlyBox, btn });
            host.Show();

            for (int i = 0; i < 20; i++)
            {
                SetForegroundWindow(host.Handle);
                host.Activate();
                btn.Focus();
                Application.DoEvents();
                if (Native.Foreground == host.Handle) break;
                Thread.Sleep(50);
            }
            if (Native.Foreground != host.Handle)
            {
                output.WriteLine($"FAIL acceptance test window could not acquire foreground focus (fg=0x{Native.Foreground.ToInt64():X}, host=0x{host.Handle.ToInt64():X})");
                output.Flush();
                return 1;
            }

            if (!InitializeTouchInjection(10, 3))
            {
                output.WriteLine($"FAIL InitializeTouchInjection failed Win32={Marshal.GetLastWin32Error()}");
                output.Flush();
                return 1;
            }

            bool visible = false;
            int showCount = 0;
            int hideCount = 0;
            using var inv = new TouchInvocation(
                show: () => { visible = true; showCount++; },
                hideOutside: () => { if (visible) { visible = false; hideCount++; } },
                isKeyboardPoint: _ => false,
                isKeyboardVisible: () => visible)
            {
                AllowOwnProcessForTest = true
            };
            inv.DiagnosticLog += line => { lock (diagLines) diagLines.Add(line); };

            Point CenterOf(Control c) => c.PointToScreen(new Point(c.Width / 2, c.Height / 2));

            // 1. Programmatic Focus() with NO touch -> must NOT open
            int prevShow = showCount;
            inputBox.Focus();
            Pump(280);
            results.Add(("1. programmatic focus without touch does not invoke keyboard", showCount == prevShow));

            // 2. Real OS mouse click on inputBox -> must NOT open
            btn.Focus();
            Pump(60);
            prevShow = showCount;
            var ptIn = CenterOf(inputBox);
            InjectMouseClick(ptIn.X, ptIn.Y);
            Pump(280);
            results.Add(("2. mouse click inside input box does not invoke keyboard", showCount == prevShow));

            // 3. Real OS touch swipe across readOnlyBox & inputBox -> must NOT open
            btn.Focus();
            Pump(60);
            prevShow = showCount;
            var roPt = CenterOf(readOnlyBox);
            InjectTouchSwipe(roPt.X - 70, roPt.Y, roPt.X + 70, roPt.Y);
            Pump(280);
            InjectTouchSwipe(ptIn.X - 70, ptIn.Y, ptIn.X + 70, ptIn.Y);
            Pump(280);
            results.Add(("3. touch swipe/scroll does not invoke keyboard", showCount == prevShow));

            // 4. Real OS touch long-press (650ms) inside inputBox -> must NOT open
            btn.Focus();
            Pump(60);
            prevShow = showCount;
            InjectTouchTap(ptIn.X, ptIn.Y, holdMs: 650);
            Pump(280);
            results.Add(("4. touch long-press (>550ms) inside input box does not invoke keyboard", showCount == prevShow));

            // 5. Real OS touch tap on Button and ReadOnly TextBox -> must NOT open
            prevShow = showCount;
            var ptBtn = CenterOf(btn);
            InjectTouchTap(ptBtn.X, ptBtn.Y, holdMs: 40);
            Pump(280);
            InjectTouchTap(roPt.X, roPt.Y, holdMs: 40);
            Pump(280);
            results.Add(("5. touch tap on non-input Button and ReadOnly box does not invoke keyboard", showCount == prevShow));

            // 6. Normal promoted touch tap invokes on writable controls (120 ms tap on inputBox & 320 ms tap on richBox)
            btn.Focus();
            Pump(60);
            prevShow = showCount;
            InjectTouchTap(ptIn.X, ptIn.Y, holdMs: 120);
            Pump(320);
            bool invokedInput = showCount > prevShow;
            visible = false;
            inv.NotifyManualHide();
            Pump(850);
            prevShow = showCount;
            var ptRich = CenterOf(richBox);
            InjectTouchTap(ptRich.X, ptRich.Y, holdMs: 320);
            Pump(320);
            bool invokedRich = showCount > prevShow;
            results.Add(("6. stationary touch tap (120ms/320ms) invokes keyboard on editable fields", invokedInput && invokedRich));
            output.WriteLine("Physical acceptance: tap any editable control (up to 600 ms) to invoke keyboard.");
            foreach (var (name, passed) in results)
                output.WriteLine($"{(passed ? "PASS" : "FAIL")} {name}");

            if (results.Any(r => !r.Passed))
            {
                output.WriteLine("--- Acceptance Diagnostic Trace ---");
                lock (diagLines)
                {
                    foreach (var line in diagLines) output.WriteLine(line);
                }
            }
            output.Flush();
            return results.All(r => r.Passed) ? 0 : 1;

            static void Pump(int ms)
            {
                long end = Environment.TickCount64 + ms;
                while (Environment.TickCount64 < end)
                {
                    Application.DoEvents();
                    Thread.Sleep(15);
                }
                Application.DoEvents();
            }

            static void InjectTouchTap(int x, int y, int holdMs)
            {
                var pt = MakeTouch(x, y, POINTER_FLAG_DOWN | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT);
                InjectTouchInput(1, new[] { pt });
                if (holdMs > 80)
                {
                    long end = Environment.TickCount64 + holdMs;
                    while (Environment.TickCount64 < end)
                    {
                        var upd = MakeTouch(x, y, POINTER_FLAG_UPDATE | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT);
                        InjectTouchInput(1, new[] { upd });
                        Application.DoEvents();
                        Thread.Sleep(45);
                    }
                }
                else
                {
                    Thread.Sleep(holdMs);
                    Application.DoEvents();
                }
                var up = MakeTouch(x, y, POINTER_FLAG_UP);
                InjectTouchInput(1, new[] { up });
            }

            static void InjectTouchSwipe(int x1, int y1, int x2, int y2)
            {
                InjectTouchInput(1, new[] { MakeTouch(x1, y1, POINTER_FLAG_DOWN | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT) });
                const int steps = 8;
                for (int s = 1; s <= steps; s++)
                {
                    Thread.Sleep(16);
                    int cx = x1 + (x2 - x1) * s / steps;
                    int cy = y1 + (y2 - y1) * s / steps;
                    InjectTouchInput(1, new[] { MakeTouch(cx, cy, POINTER_FLAG_UPDATE | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT) });
                    Application.DoEvents();
                }
                InjectTouchInput(1, new[] { MakeTouch(x2, y2, POINTER_FLAG_UP) });
            }

            static void InjectMouseClick(int x, int y)
            {
                int sw = Math.Max(1, GetSystemMetrics(0));
                int sh = Math.Max(1, GetSystemMetrics(1));
                int ax = (int)Math.Round(x * 65535.0 / Math.Max(1, sw - 1));
                int ay = (int)Math.Round(y * 65535.0 / Math.Max(1, sh - 1));
                var inputs = new[]
                {
                    new MOUSE_INPUT_WRAPPER { type = 0, mi = new MOUSEINPUT { dx = ax, dy = ay, dwFlags = 0x8001 | 0x0002 } },
                    new MOUSE_INPUT_WRAPPER { type = 0, mi = new MOUSEINPUT { dx = ax, dy = ay, dwFlags = 0x8001 | 0x0004 } }
                };
                SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<MOUSE_INPUT_WRAPPER>());
            }

            static POINTER_TOUCH_INFO MakeTouch(int x, int y, uint flags) => new()
            {
                pointerInfo = new POINTER_INFO
                {
                    pointerType = 2, // PT_TOUCH
                    pointerId = 0,
                    pointerFlags = flags | POINTER_FLAG_PRIMARY,
                    ptPixelLocation = new POINT { X = x, Y = y }
                },
                touchFlags = 0,
                touchMask = 0x07, // CONTACTAREA | ORIENTATION | PRESSURE
                rcContact = new RECT { Left = x - 2, Top = y - 2, Right = x + 2, Bottom = y + 2 },
                orientation = 90,
                pressure = 32000
            };
        }

        const uint POINTER_FLAG_INRANGE = 0x00000002;
        const uint POINTER_FLAG_INCONTACT = 0x00000004;
        const uint POINTER_FLAG_PRIMARY = 0x00002000;
        const uint POINTER_FLAG_DOWN = 0x00010000;
        const uint POINTER_FLAG_UPDATE = 0x00020000;
        const uint POINTER_FLAG_UP = 0x00040000;

        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        struct POINTER_INFO
        {
            public uint pointerType;
            public uint pointerId;
            public uint frameId;
            public uint pointerFlags;
            public IntPtr sourceDevice;
            public IntPtr hwndTarget;
            public POINT ptPixelLocation;
            public POINT ptHimetricLocation;
            public POINT ptPixelLocationRaw;
            public POINT ptHimetricLocationRaw;
            public uint dwTime;
            public uint historyCount;
            public int InputData;
            public uint dwKeyStates;
            public ulong PerformanceCount;
            public int ButtonChangeType;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct POINTER_TOUCH_INFO
        {
            public POINTER_INFO pointerInfo;
            public uint touchFlags;
            public uint touchMask;
            public RECT rcContact;
            public RECT rcContactRaw;
            public uint orientation;
            public uint pressure;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MOUSEINPUT
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct KEYBDINPUT_PAD
        {
            public ushort wVk, wScan;
            public uint dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Explicit)]
        struct MOUSE_INPUT_UNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT_PAD ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MOUSE_INPUT_WRAPPER
        {
            public uint type;
            public MOUSE_INPUT_UNION u;
            public MOUSEINPUT mi { get => u.mi; set => u.mi = value; }
        }

        static IntPtr LP(int x, int y) => (IntPtr)((y << 16) | (x & 0xFFFF));

        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int nIndex);
        [DllImport("user32.dll", SetLastError = true)] static extern bool InitializeTouchInjection(uint maxCount, uint dwMode);
        [DllImport("user32.dll", SetLastError = true)] static extern bool InjectTouchInput(uint count, [In] POINTER_TOUCH_INFO[] contacts);
        [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint nInputs, MOUSE_INPUT_WRAPPER[] pInputs, int cbSize);
    }
}
