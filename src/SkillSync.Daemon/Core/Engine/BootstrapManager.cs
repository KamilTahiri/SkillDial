using SkillSync.Daemon.Watchers;
using SkillSync.Daemon.Core.Models;

namespace SkillSync.Daemon.Core.Engine;

public static class BootstrapManager
{
    /// <summary>Claude pre-approvals while the bootstrap is active. Optional diagnostics and source checks use client permissions.</summary>
    public static readonly string[] McpToolNames =
    [
        "list_skills", "get_skill", "save_skill", "delete_skill", "set_skill_delivery", "list_tags", "manage_tags",
        "inspect_projects", "configure_project", "find_community_skills", "preview_community_skill", "import_skill",
        "audit", "test_skill_trigger"
    ];

    public static CanonicalSkillModel CreateBootstrapSkillModel()
    {
        return new CanonicalSkillModel
        {
            Name = SyncEngine.BootstrapSkillName,
            Title = "SkillDial Bootstrap Protocol",
            Version = "3.0.0",
            SourceCategory = "system",
            OriginProvider = "SkillDial System",
            Description = "For every relevant skill, MUST read its full SKILL.md and relevant references. Never rely on descriptions alone. Read this protocol before SkillDial changes.",
            WhenToUse = string.Empty,
            SummaryShort = string.Empty,
            Tags = ["system", "skilldial", "meta-skill"],
            Targets = new SkillTargetsConfig
            {
                Claude = new ClaudeTargetConfig
                {
                    Enabled = true,
                    AllowedTools = McpToolNames.Select(name => "mcp__skilldial__" + name).ToList()
                },
                Gemini = new GeminiTargetConfig { Enabled = true },
                Codex = new CodexTargetConfig { Enabled = true }
            },
            InstructionsMarkdown =
                """
                # SkillDial protocol

                ## A. Read before acting
                Read each relevant SKILL.md completely and the references needed for this task. Descriptions identify applicable skills. Never act on a description alone. Resolve conflicting instructions before consequential actions.

                ## B. Inspect before proposing
                Check existing implementations, documentation, tools and skills first. Distinguish available, partial and missing functionality. Verify assumptions against the product.

                ## C. Respect authorization
                Stay within the requested scope. Investigation, implementation and local installation do not imply permission to change versions, commit, push, tag or release. Obtain explicit approval for those actions.

                ## D. Manage centrally
                Use SkillDial MCP. Never manually edit, copy or delete synced files in provider or project folders. If unavailable, restore the connection first. Check `list_skills` before creating. For updates pass the `content_hash` from `get_skill` as `expected_hash` to `save_skill`. On conflict re-read and merge. Verify delivery.
                A description is a trigger + pointer, never a summary of the rules. Require reading the full SKILL.md for guardrails.

                ## E. Reusable lessons
                Propose skill changes for recurring patterns or lasting preferences. Avoid one-off details. Confirm before saving.

                ## F. Projects
                - Working outside a project folder? List projects with `inspect_projects` without arguments. Pass `project` (name or ID) to inspect descriptions, tags and scope. Use `get_skill` with `include_files: true` for relevant content and references without linking.
                - Inspect the actual absolute `path` first. Check inherited and Global delivery. If a relevant Project-only pack is missing, offer once to attach it. When unsure, ask about those specific skills.
                - Multi-directory projects share selection, followed tags, exclusions and targets. Each directory has its own settings. An `umbrella: true` directory delivers into direct eligible subfolders across a `.git` boundary, not its root. A standalone folder normally uses `umbrella: false`.
                - Show the exact destination, affected directories and selection changes, including replacements. Require explicit confirmation before linking or changing projects, including via imports or tags. Then use `configure_project` with `path` and `join_project` to link, or approved add/remove/replace options. Verify with `inspect_projects`. Tags follow future matches unless `tag_mode: "once"`.

                ## Imports
                Check `inspect_projects` and `list_tags` first. Place approved selections in `import_skill`. Ask before a Global import and disclose `global_budget`. For `needs_confirmation`, show scripts and wait for approval before repeating with the returned revision and `confirm_scripts: true`.

                ## Tags
                Reuse existing tags. Use 1-3 short lowercase tags for new skills and leave tags alone on minor edits. Confirm new, merged or deleted tags. Never interrupt unrelated work about tags.

                ## Library audits
                Suggest Project-only scope for niche packs. When `audit` reports a budget `warning` or `over`, suggest this once. “Which skill triggers for X?” → `test_skill_trigger` with X.
                """
        };
    }

    public static async Task EnsureBootstrapSkillSeededAsync(SyncEngine engine, CancellationToken ct = default)
    {
        // Inspect-only: the bootstrap skill is written when the user enables sync.
        if (engine.IsInspectOnly) return;
        var model = CreateBootstrapSkillModel();
        await engine.UpsertSkillDirectAsync(model, "bootstrap-seed", ct).ConfigureAwait(false);
        await RetirePreRenameBootstrapAsync(engine, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 3.0 renamed the product to SkillDial: the old <c>00-skillhub-bootstrap</c> moves to SkillDial's trash and its owned
    /// copies in the AI tool folders are withdrawn (hash-checked like any delete), so agents see one bootstrap skill.
    /// </summary>
    public static async Task RetirePreRenameBootstrapAsync(SyncEngine engine, CancellationToken ct = default)
    {
        if (engine.IsInspectOnly) return;
        try
        {
            await engine.DeleteSkillDirectAsync(ProviderDiscoveryService.PreRenameBootstrapSkillName, "bootstrap-seed", ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SkillConflictException or InvalidOperationException)
        {
            // An edited copy stays where it is; the next start tries again.
        }
    }
}
