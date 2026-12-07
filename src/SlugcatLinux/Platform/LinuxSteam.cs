using System;
using System.Collections.Generic;
using System.IO;

namespace RainWorldDesktopPet.Desktop
{
    /// <summary>Steam install roots on Linux (replaces the Windows registry lookup).</summary>
    internal static class LinuxSteam
    {
        internal static IEnumerable<string> Roots()
        {
            string home = Environment.GetEnvironmentVariable("HOME") ?? string.Empty;
            string[] candidates =
            {
                Path.Combine(home, ".local", "share", "Steam"),
                Path.Combine(home, ".steam", "steam"),
                Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam")
            };
            foreach (string candidate in candidates)
            {
                if (Directory.Exists(candidate)) yield return candidate;
            }
        }
    }
}
