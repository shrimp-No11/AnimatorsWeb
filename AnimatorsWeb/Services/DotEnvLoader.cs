using System;
using System.Collections.Generic;
using System.IO;

namespace AnimatorsWeb.Services
{
    /// <summary>
    /// Минимальный загрузчик .env для локальной разработки.
    /// Файл .env уже исключён из git, поэтому секреты не попадут в репозиторий.
    /// </summary>
    public static class DotEnvLoader
    {
        public static Dictionary<string, string?> Load(params string?[] startDirectories)
        {
            var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var file = FindFile(startDirectories);
            if (file == null) return result;

            foreach (var rawLine in File.ReadAllLines(file))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#') continue;

                if (line.StartsWith("export ", StringComparison.OrdinalIgnoreCase))
                    line = line[7..].Trim();

                var eq = line.IndexOf('=');
                if (eq <= 0) continue;

                var key = line[..eq].Trim();
                var value = line[(eq + 1)..].Trim();

                // Убираем парные кавычки, если они есть.
                if (value.Length >= 2 &&
                    ((value[0] == '"' && value[^1] == '"') ||
                     (value[0] == '\'' && value[^1] == '\'')))
                {
                    value = value[1..^1];
                }

                result[key] = value;
            }

            return result;
        }

        private static string? FindFile(params string?[] startDirectories)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var start in startDirectories)
            {
                if (string.IsNullOrWhiteSpace(start)) continue;

                var dir = new DirectoryInfo(start);
                for (int i = 0; i < 5 && dir != null; i++, dir = dir.Parent)
                {
                    var candidate = Path.Combine(dir.FullName, ".env");
                    if (seen.Add(candidate) && File.Exists(candidate))
                        return candidate;
                }
            }

            return null;
        }
    }
}
