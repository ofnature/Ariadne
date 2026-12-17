using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Ariadne.Seeding;

/// <summary>
/// Another season's mesh of the same zone, to route on while this season's is built.
///
/// <para>The festival layers are part of the cache key, so the first visit to a town in a new
/// season finds no mesh, and for the 11 to 17 s the capture and build take every path request
/// was refused. SealBreaker's farm stopped that way in all three Grand Company towns on
/// 2026-12-17. Seasonal decorations move few walls: Limsa's repair route came out the same on
/// three seasons' meshes.</para>
///
/// <para>Only where a season is decoration: towns, housing and open-world fields. Elsewhere the
/// same part of the key is the place itself: ocean fishing's stops and routes, and Cosmic
/// Exploration's construction stages. Everything but the season must match, so another
/// island's layout or another shared-group state never stands in.</para>
/// </summary>
internal static class MeshStandIn
{
    private static readonly string[] DecoratedKinds = ["twn", "hou", "ind", "fld"];
    private const int SeasonPart = 2; // {bg}__{filter}__{festivals}__{shared groups}[__{island}]

    /// <summary>Whether <paramref name="candidate"/> is <paramref name="wanted"/> in another season.</summary>
    public static bool Matches(string wanted, string candidate)
    {
        var a = Parts(wanted);
        var b = Parts(candidate);
        if (a.Length <= SeasonPart || a.Length != b.Length || a[SeasonPart] == b[SeasonPart])
            return false;
        if (!a[0].Split('_').Any(p => DecoratedKinds.Contains(p)))
            return false;
        for (var i = 0; i < a.Length; i++)
        {
            if (i != SeasonPart && a[i] != b[i])
                return false;
        }
        return true;
    }

    /// <summary>The keys that could stand in, best first: directories in the order given (live
    /// captures before anything else), newest file first within one. Only files with a current
    /// header, because asking the service for a mesh it cannot serve makes it start a build.</summary>
    public static List<string> Find(string wanted, IReadOnlyList<string> directories)
    {
        var found = new List<string>();
        var parts = Parts(wanted);
        if (parts.Length <= SeasonPart)
            return found;
        foreach (var directory in directories)
        {
            try
            {
                if (!Directory.Exists(directory))
                    continue;
                found.AddRange(new DirectoryInfo(directory).GetFiles($"{parts[0]}__{parts[1]}__*.navmesh")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Where(f => Matches(wanted, Path.GetFileNameWithoutExtension(f.Name))
                        && NavmeshHeader.TryRead(f.FullName, out var header) && header.IsCurrent)
                    .Select(f => Path.GetFileNameWithoutExtension(f.Name)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // an unreadable folder offers nothing
            }
        }
        return [.. found.Distinct()];
    }

    private static string[] Parts(string key) => key.Split(["__"], StringSplitOptions.None);
}
