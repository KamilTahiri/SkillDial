using SkillSync.Daemon.Core.Models;
using SkillSync.Daemon.Watchers;

namespace SkillSync.Daemon.Core.Engine;

/// <summary>
/// Search relevance tiers shared by the Library, the Projects tab (wwwroot/js/state.js searchRank) and MCP list_skills:
/// 0 exact name, slug or title; 1 name or title starts with the query; 2 name or title contains it; 3 a tag matches;
/// 4 description or "when to use"; 5 anything else (instructions, files). Lower is better.
/// </summary>
public static class SkillSearch
{
    public static int Rank(CanonicalSkillModel skill, string? query)
    {
        var text = query?.Trim() ?? "";
        if (text.Length == 0) return 0;
        var slug = ProviderDiscoveryService.NormalizeSlug(text);
        string[] names = [skill.Name, skill.GetEffectiveTitle()];
        bool Any(Func<string, string, bool> test) =>
            names.Any(name => test(name, text) || (slug.Length > 0 && test(name, slug)));
        if (Any((name, value) => name.Equals(value, StringComparison.OrdinalIgnoreCase))) return 0;
        if (Any((name, value) => name.StartsWith(value, StringComparison.OrdinalIgnoreCase))) return 1;
        if (Any((name, value) => name.Contains(value, StringComparison.OrdinalIgnoreCase))) return 2;
        var terms = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Matches(string? field) => !string.IsNullOrEmpty(field) &&
            (field.Contains(text, StringComparison.OrdinalIgnoreCase) || terms.All(term => field.Contains(term, StringComparison.OrdinalIgnoreCase)));
        if (skill.Tags.Any(Matches)) return 3;
        if (Matches(skill.Description + " " + skill.WhenToUse)) return 4;
        return 5;
    }
}
