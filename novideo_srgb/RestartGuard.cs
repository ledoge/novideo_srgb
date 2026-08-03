using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace novideo_srgb
{
    internal static class RestartGuard
    {
        private const int MaxRestartsPerHour = 3;

        public static bool TryRecordRestart(string guardPath)
        {
            var now = DateTime.UtcNow;
            var recent = LoadTimestamps(guardPath).Where(t => now - t < TimeSpan.FromHours(1)).ToList();

            if (recent.Count >= MaxRestartsPerHour)
            {
                return false;
            }

            recent.Add(now);
            SaveTimestamps(guardPath, recent);
            return true;
        }

        private static List<DateTime> LoadTimestamps(string guardPath)
        {
            if (!File.Exists(guardPath))
            {
                return new List<DateTime>();
            }

            try
            {
                return File.ReadAllLines(guardPath)
                    .Select(line => DateTime.TryParse(line, out var timestamp) ? timestamp : (DateTime?)null)
                    .Where(timestamp => timestamp.HasValue)
                    .Select(timestamp => timestamp.Value)
                    .ToList();
            }
            catch
            {
                return new List<DateTime>();
            }
        }

        private static void SaveTimestamps(string guardPath, List<DateTime> timestamps)
        {
            File.WriteAllLines(guardPath, timestamps.Select(t => t.ToString("o")));
        }
    }
}
