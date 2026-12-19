using SkillSync.Daemon.Watchers;
using SkillSync.Daemon.Core.Models;

namespace SkillSync.Daemon.Core.Engine;

public static class BootstrapManager
{
    /// <summary>Every SkillDial MCP tool, pre-approved for Claude while the bootstrap skill is active.</summary>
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
            Description = "Rules for SkillDial MCP tools: creating, editing, tagging, importing, scoping or deleting skills, project skill sets and library audits.",
            WhenToUse = "Use before any SkillDial call that changes skills, tags, projects or imports, and before editing ~/.claude/skills, ~/.gemini/skills or ~/.agents/skills. Read the full SKILL.md first.",
            SummaryShort = "Rules for managing skills through SkillDial's MCP tools; read before changing skills, tags, projects or imports.",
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

                SkillDial keeps one copy of every skill (`~/.skilldial/skills/<slug>/SKILL.md`) and syncs it to every AI tool and project.

                ## Always
                1. Change skills only with SkillDial tools. Never copy or edit `SKILL.md` files between tool folders by hand. If the `skilldial` server is unreachable, write to `~/.skilldial/skills/<slug>/` and SkillDial picks it up.
                2. Before creating a skill, check `list_skills`. Updating needs `expected_hash` (the `content_hash` from `get_skill` or your last `save_skill`). On a conflict, re-read, merge, retry; never overwrite blindly.
                3. A description is a trigger + pointer, never a summary of the rules. If the body has guardrails, the description says the AI MUST read the full SKILL.md before acting.

                ## Imports
                4. First check `inspect_projects` (with the folder you work in) and `list_tags` (`include_skills: false`).
                5. Place the skill in the `import_skill` call itself. When it clearly belongs to a known project, pass `projects` (that makes it Project-only); when existing tags fit, pass `tags`. Do this without asking, then report in one line what you applied.
                6. Ask first only when project vs. Global is unclear, when you would invent a new tag, or before a Global import (mention the always-loaded cost, above all when `global_budget` is `warning` or `over`).
                7. A `needs_confirmation` result lists scripts: show them, and only after a yes call again with the returned `revision` and `confirm_scripts: true`.

                ## Scope and projects
                8. Global skills load into every chat. Niche packs (a framework, a cloud provider, one client's stack) belong in Project-only (`set_skill_delivery` with `scope: "project"`), attached per repository with `configure_project` (tags are followed by default, so skills tagged later arrive too; `tag_mode: "once"` copies today's matches). When `audit` reports a budget `warning` or `over`, suggest this once.
                9. When the workspace matches a Project-only pack the project lacks (for example `*.tf` files for an infrastructure pack, `.proto` files for a gRPC pack), offer once to attach it.
                10. Working outside a project folder and the user names a project: `inspect_projects` with `project`, then `get_skill` for the skills you need.
                11. A folder that groups separate Git repositories: suggest `umbrella: true`, because IDE tools may stop at each `.git` boundary.

                ## Tags
                12. Reuse existing tags. New skills get 1-3 short lowercase tags; leave tags alone on minor edits. Fix hygiene with `manage_tags`, but ask before inventing, merging or deleting a tag whose purpose is unclear. Never interrupt unrelated work about tags.

                ## Shortcuts
                - "Audit my skills" → `audit`. "Which skill triggers for X?" → `test_skill_trigger` with X.
                - When unsure whether a skill belongs to a project, ask about those specific skills before changing anything.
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
