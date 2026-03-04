using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PDF_Spellcheck
{
    public static class DictionaryAudit
    {
        public static void AuditEnglishDictionary(string dictPath)
        {
            if (!File.Exists(dictPath))
            {
                System.Windows.MessageBox.Show("Dictionary not found:\n" + dictPath);
                return;
            }

            var words = File.ReadAllLines(dictPath)
                .Select(w => w.Trim().ToLower())
                .Where(w => !string.IsNullOrWhiteSpace(w))
                .ToHashSet();

            var flagged = new List<string>();

            foreach (var word in words)
            {
                // 🔎 Rule 1 — Missing final letter
                foreach (char c in "abcdefghijklmnopqrstuvwxyz")
                {
                    if (words.Contains(word + c))
                    {
                        flagged.Add($"{word} → possible missing final letter (matches {word + c})");
                        break;
                    }
                }

                // 🔎 Rule 2 — obvious glued web typos
                if (word == "alot" ||
                    word == "aswell" ||
                    word == "atleast" ||
                    word == "becuase" ||
                    word == "begining" ||
                    word == "belive" ||
                    word == "abou")
                {
                    flagged.Add($"{word} → known common typo");
                }

                // 🔎 Rule 3 — suspicious 3–4 letter fragments ending oddly
                if (word.Length <= 4 &&
                    word.Length >= 3 &&
                    !IsLikelyRealShortWord(word))
                {
                    if (!word.All(char.IsLetter))
                        continue;

                    flagged.Add($"{word} → suspicious short fragment");
                }
            }

            var outPath = Path.Combine(
                Path.GetDirectoryName(dictPath)!,
                "dict_en_suspects.txt");

            File.WriteAllLines(outPath, flagged.Distinct());

            System.Windows.MessageBox.Show(
                $"Audit complete.\n\nFlagged: {flagged.Distinct().Count()} entries\n\nOutput:\n{outPath}");
        }

        private static bool IsLikelyRealShortWord(string w)
        {
            string[] safe =
            {
        "and","for","the","you","not","all","any","are","but","can",
        "con","pro","pre","sub","non","air","bus","car","gas","oil"
    };

            return safe.Contains(w);
        }

        private static bool IsSafeShortWord(string w)
        {
            string[] safe =
            {
                "and","for","the","you","not","all","any","are","but","can",
                "con","pro","pre","sub","non"
            };

            return safe.Contains(w);
        }

        private static bool EditDistanceOne(string a, string b)
        {
            if (Math.Abs(a.Length - b.Length) > 1) return false;

            if (a.Length == b.Length)
                return a.Zip(b, (x, y) => x == y ? 0 : 1).Sum() == 1;

            if (a.Length + 1 == b.Length)
            {
                for (int i = 0; i < b.Length; i++)
                    if (a == b.Remove(i, 1)) return true;

                return false;
            }

            if (b.Length + 1 == a.Length)
            {
                for (int i = 0; i < a.Length; i++)
                    if (b == a.Remove(i, 1)) return true;

                return false;
            }

            return false;
        }
    }
}
