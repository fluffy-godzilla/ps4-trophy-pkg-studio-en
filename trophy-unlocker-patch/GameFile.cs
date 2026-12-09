// GameFile.cs — Finds the four files required for packaging in a folder.
//
// When adding a game manually, the supplied directory structure can vary:
//   - The four files directly
//   - An extracted sce_sys/ structure
//   - An outer Image0/ directory
//   - Trophy files under sce_sys/trophy/
// Search common locations in order, then fall back to recursive search.
using System;
using System.IO;

internal static class GameFile
{
    public static string Find(string dir, string name)
    {
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name))
            return null;

        string[] candidates = new string[]
        {
            Path.Combine(dir, name),
            Path.Combine(dir, "sce_sys", name),
            Path.Combine(dir, "trophy", name),
            Path.Combine(dir, "sce_sys", "trophy", name),
            Path.Combine(dir, "Image0", "sce_sys", name),
            Path.Combine(dir, "Image0", "sce_sys", "trophy", name)
        };

        foreach (string c in candidates)
        {
            if (File.Exists(c))
                return c;
        }

        try
        {
            string[] found = Directory.GetFiles(dir, name, SearchOption.AllDirectories);
            if (found.Length > 0)
                return found[0];
        }
        catch
        {
            // Ignore inaccessible paths or paths that are too long.
        }
        return null;
    }
}
