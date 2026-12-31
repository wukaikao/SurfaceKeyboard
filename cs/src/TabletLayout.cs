namespace GlideKey
{
    enum KeyboardPage { Letters, Symbols1, Symbols2, Emoji }
    enum KeyRole { Primary, Secondary, Accent, Space }

    readonly record struct TabletKey(
        string Label,
        string SubLabel = "",
        int VirtualKey = 0,
        string Action = "",
        char Literal = '\0',
        string Text = "",
        char FlickChar = '\0',
        string FlickText = "",
        char HoldLeftChar = '\0',
        char HoldRightChar = '\0',
        float Width = 1f,
        KeyRole Role = KeyRole.Primary);

    static class TabletLayout
    {
        static readonly string[] PhysicalDaqian = { "1234567890-", "QWERTYUIOP", "ASDFGHJKL;", "ZXCVBNM,./" };
        static readonly string[] Bopomofo = { "ㄅㄉˇˋㄓˊ˙ㄚㄞㄢㄦ", "ㄆㄊㄍㄐㄔㄗㄧㄛㄟㄣ", "ㄇㄋㄎㄑㄕㄘㄨㄜㄠㄤ", "ㄈㄌㄏㄒㄖㄙㄩㄝㄡㄥ" };

        static readonly string[] EnglishRow1 = { "Q", "W", "E", "R", "T", "Y", "U", "I", "O", "P" };
        static readonly char[] EnglishFlick1 = { '1', '2', '3', '4', '5', '6', '7', '8', '9', '0' };
        static readonly string[] EnglishRow2 = { "A", "S", "D", "F", "G", "H", "J", "K", "L" };
        static readonly char[] EnglishFlick2 = { '@', '#', '$', '&', '*', '(', ')', '\'', '"' };
        static readonly string[] EnglishRow3 = { "Z", "X", "C", "V", "B", "N", "M" };
        static readonly char[] EnglishFlick3 = { '!', '?', ':', ';', '/', '-', '_' };

        static readonly string[][] EmojiRows =
        {
            new[] { "😀", "😂", "🥰", "😎", "🤔", "😭", "🙏", "👍", "❤️", "🔥" },
            new[] { "🎉", "✨", "👀", "😅", "🥺", "😴", "🤯", "🥳", "👏", "💯" },
            new[] { "🙌", "🤝", "👌", "✌️", "🫶", "☀️", "🌧️", "☕", "🍜", "💻" },
        };

        public static (TabletKey[][] Left, TabletKey[][] Right) Get(
            bool zhuyin,
            KeyboardPage page,
            bool split,
            bool shift = false,
            bool capsLock = false,
            bool simplified = false)
        {
            var rows = new List<TabletKey[]>();
            var backspace = new TabletKey("⌫", VirtualKey: VK.Back, Action: "backspace", Width: 1.55f, Role: KeyRole.Secondary);
            var enter = new TabletKey("↵", VirtualKey: VK.Enter, Action: "enter", Width: 1.45f, Role: KeyRole.Accent);
            var space = new TabletKey(zhuyin ? (simplified ? "注音(简)" : "注音") : "English", VirtualKey: VK.Space, Action: "space", Width: 4.3f, Role: KeyRole.Space);
            var language = new TabletKey(zhuyin ? "中／英" : "EN／中", Action: "language", Width: 1.1f, Role: KeyRole.Secondary);
            var emoji = new TabletKey("☺", Action: "emoji", Width: 0.95f, Role: KeyRole.Secondary);
            string returnLabel = zhuyin ? "注音" : "ABC";

            switch (page)
            {
                case KeyboardPage.Symbols1:
                {
                    rows.Add("1234567890".Select(c => new TabletKey(c.ToString(), VirtualKey: c, Literal: c)).ToArray());
                    string r2 = zhuyin ? "－／：；（）「」、～" : "-/:;()$&@\"";
                    rows.Add(r2.Select(c => new TabletKey(c.ToString(), Literal: c)).ToArray());
                    string r3 = zhuyin ? "。，？！『』…" : ".,?!'_…";
                    rows.Add(new[] { new TabletKey("#+=", Action: "symbols2", Width: 1.5f, Role: KeyRole.Secondary) }
                        .Concat(r3.Select(c => new TabletKey(c.ToString(), Literal: c)))
                        .Append(backspace with { Width = 1.5f })
                        .ToArray());
                    var letters = new TabletKey(returnLabel, Action: "letters", Width: 1.3f, Role: KeyRole.Secondary);
                    var comma = new TabletKey(zhuyin ? "，" : ",", Literal: zhuyin ? '，' : ',', Width: 0.85f);
                    var period = new TabletKey(zhuyin ? "。" : ".", Literal: zhuyin ? '。' : '.', Width: 0.85f);
                    if (!split)
                        rows.Add(new[] { letters, language, emoji, comma, space with { Width = 3.55f }, period, enter });
                    else
                    {
                        var (l, r) = SplitRows(rows);
                        l.Add(new[] { letters, language, emoji, space with { Width = 1.85f } });
                        r.Add(new[] { space with { Width = 1.85f }, comma, period, enter });
                        return (l.ToArray(), r.ToArray());
                    }
                    return (rows.ToArray(), Array.Empty<TabletKey[]>());
                }

                case KeyboardPage.Symbols2:
                {
                    rows.Add("[]{}#%^*+=".Select(c => new TabletKey(c.ToString(), Literal: c)).ToArray());
                    rows.Add("_\\|~<>€£¥•".Select(c => new TabletKey(c.ToString(), Literal: c)).ToArray());
                    rows.Add(new[] { new TabletKey("123", Action: "symbols1", Width: 1.5f, Role: KeyRole.Secondary) }
                        .Concat("「」《》、—·".Select(c => new TabletKey(c.ToString(), Literal: c)))
                        .Append(backspace with { Width = 1.5f })
                        .ToArray());
                    var letters = new TabletKey(returnLabel, Action: "letters", Width: 1.3f, Role: KeyRole.Secondary);
                    var comma = new TabletKey(zhuyin ? "，" : ",", Literal: zhuyin ? '，' : ',', Width: 0.85f);
                    var period = new TabletKey(zhuyin ? "。" : ".", Literal: zhuyin ? '。' : '.', Width: 0.85f);
                    if (!split)
                        rows.Add(new[] { letters, language, emoji, comma, space with { Width = 3.55f }, period, enter });
                    else
                    {
                        var (l, r) = SplitRows(rows);
                        l.Add(new[] { letters, language, emoji, space with { Width = 1.85f } });
                        r.Add(new[] { space with { Width = 1.85f }, comma, period, enter });
                        return (l.ToArray(), r.ToArray());
                    }
                    return (rows.ToArray(), Array.Empty<TabletKey[]>());
                }

                case KeyboardPage.Emoji:
                {
                    foreach (var er in EmojiRows)
                        rows.Add(er.Select(e => new TabletKey(e, Text: e)).ToArray());
                    var letters = new TabletKey(returnLabel, Action: "letters", Width: 1.4f, Role: KeyRole.Secondary);
                    var sym = new TabletKey("123", Action: "symbols1", Width: 1.15f, Role: KeyRole.Secondary);
                    if (!split)
                        rows.Add(new[] { letters, language, sym, space with { Width = 3.75f }, backspace with { Width = 1.3f }, enter with { Width = 1.3f } });
                    else
                    {
                        var (l, r) = SplitRows(rows);
                        l.Add(new[] { letters, language, sym, space with { Width = 1.75f } });
                        r.Add(new[] { space with { Width = 1.75f }, backspace with { Width = 1.25f }, enter with { Width = 1.25f } });
                        return (l.ToArray(), r.ToArray());
                    }
                    return (rows.ToArray(), Array.Empty<TabletKey[]>());
                }

                default: // Letters
                {
                    var sym = new TabletKey("123", Action: "symbols1", Width: 1.3f, Role: KeyRole.Secondary);
                    if (zhuyin)
                    {
                        // Standard Daqian 4-row on an 11.0u grid:
                        // Row 1: 11 keys ending in ㄦ (0xBD)
                        // Rows 2 & 3: 10 keys stretched cleanly across 11.0u
                        // Row 4: ㄈ ... ㄥ followed by ⌫
                        float row1W = 1.0f;
                        rows.Add(Bopomofo[0].Select((c, col) =>
                            MakeZhuyinKey(c, PhysicalDaqian[0][col], row1W)).ToArray());

                        float midWidth = split ? 1.0f : 1.1f;
                        rows.Add(Bopomofo[1].Select((c, col) =>
                            MakeZhuyinKey(c, PhysicalDaqian[1][col], midWidth)).ToArray());
                        rows.Add(Bopomofo[2].Select((c, col) =>
                            MakeZhuyinKey(c, PhysicalDaqian[2][col], midWidth)).ToArray());

                        float row4KeyW = split ? 1.0f : 0.96f;
                        rows.Add(Bopomofo[3].Select((c, col) =>
                            MakeZhuyinKey(c, PhysicalDaqian[3][col], row4KeyW))
                            .Append(backspace with { Width = split ? 1.3f : 1.4f })
                            .ToArray());

                        var comma = new TabletKey("，", Literal: '，', Width: 0.9f);
                        var period = new TabletKey("。", Literal: '。', Width: 0.9f);
                        if (!split)
                        {
                            rows.Add(new[]
                            {
                                sym,
                                language,
                                emoji with { Width = 1.0f },
                                comma,
                                space with { Width = 4.3f },
                                period,
                                enter with { Width = 1.5f }
                            });
                            return (rows.ToArray(), Array.Empty<TabletKey[]>());
                        }
                        var (l, rRows) = SplitRows(rows, rowCuts: new[] { 5, 5, 5, 5 });
                        l.Add(new[] { sym, language, emoji, space with { Width = 1.85f } });
                        rRows.Add(new[] { space with { Width = 1.85f }, comma, period, enter with { Width = 1.35f } });
                        return (l.ToArray(), rRows.ToArray());
                    }
                    else
                    {
                        bool upper = shift || capsLock;
                        rows.Add(EnglishRow1.Select((s, i) => MakeEnglishKey(s, EnglishFlick1[i], upper)).ToArray());
                        rows.Add(EnglishRow2.Select((s, i) => MakeEnglishKey(s, EnglishFlick2[i], upper)).ToArray());
                        string shiftGlyph = capsLock ? "⇪" : "⇧";
                        rows.Add(new[] { new TabletKey(shiftGlyph, Action: "shift", Width: 1.45f, Role: (shift || capsLock) ? KeyRole.Accent : KeyRole.Secondary) }
                            .Concat(EnglishRow3.Select((s, i) => MakeEnglishKey(s, EnglishFlick3[i], upper)))
                            .Append(backspace with { Width = 1.55f })
                            .ToArray());

                        var comma = new TabletKey(",", Literal: ',', FlickChar: '!', SubLabel: "!", Width: 0.85f);
                        var period = new TabletKey(".", Literal: '.', FlickChar: '?', SubLabel: "?", Width: 0.85f);
                        if (!split)
                        {
                            rows.Add(new[] { sym, language, emoji, comma, space with { Width = 3.55f }, period, enter });
                            return (rows.ToArray(), Array.Empty<TabletKey[]>());
                        }
                        var (l, r) = SplitRows(rows);
                        l.Add(new[] { sym, language, emoji, space with { Width = 1.85f } });
                        r.Add(new[] { space with { Width = 1.85f }, comma, period, enter });
                        return (l.ToArray(), r.ToArray());
                    }
                }
            }
        }

        static TabletKey MakeZhuyinKey(char bopomofo, char physKey, float width)
        {
            var (left, right) = physKey switch
            {
                >= 'A' and <= 'Z' => (physKey, char.ToLowerInvariant(physKey)),
                '1' => ('!', '1'),
                '2' => ('@', '2'),
                '3' => ('#', '3'),
                '4' => ('$', '4'),
                '5' => ('%', '5'),
                '6' => ('^', '6'),
                '7' => ('&', '7'),
                '8' => ('*', '8'),
                '9' => ('(', '9'),
                '0' => (')', '0'),
                '-' => ('_', '-'),
                ';' => (':', ';'),
                ',' => ('<', ','),
                '.' => ('>', '.'),
                '/' => ('?', '/'),
                _ => ('\0', '\0')
            };
            return new TabletKey(
                Label: bopomofo.ToString(),
                SubLabel: physKey.ToString(),
                VirtualKey: DaqianVk(physKey),
                Literal: bopomofo,
                HoldLeftChar: left,
                HoldRightChar: right,
                Width: width);
        }

        static TabletKey MakeEnglishKey(string upperLetter, char flick, bool upper)
        {
            char ch = upper ? upperLetter[0] : char.ToLowerInvariant(upperLetter[0]);
            return new TabletKey(
                Label: ch.ToString(),
                SubLabel: flick.ToString(),
                VirtualKey: upperLetter[0],
                Literal: ch,
                FlickChar: flick);
        }

        static (List<TabletKey[]> Left, List<TabletKey[]> Right) SplitRows(List<TabletKey[]> rows, int[] rowCuts = null)
        {
            var left = new List<TabletKey[]>(rows.Count + 1);
            var right = new List<TabletKey[]>(rows.Count + 1);
            for (int r = 0; r < rows.Count; r++)
            {
                var row = rows[r];
                int cut = rowCuts != null && r < rowCuts.Length ? Math.Min(rowCuts[r], row.Length) : (row.Length + 1) / 2;
                left.Add(row[..cut]);
                right.Add(row[cut..]);
            }
            return (left, right);
        }

        static int DaqianVk(char key) => key switch
        {
            '-' => VK.Minus,
            ';' => VK.Semicolon,
            ',' => VK.Comma,
            '.' => VK.Period,
            '/' => VK.Slash,
            _ => key
        };
    }
}
