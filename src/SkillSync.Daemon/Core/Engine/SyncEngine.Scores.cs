using System.Text.Json;
using SkillSync.Daemon.Core.Parsing;

namespace SkillSync.Daemon.Core.Engine;

public sealed partial class SyncEngine
{
    private readonly object _scoresLock = new();
    private readonly Dictionary<string, (long Revision, string Hash, int Score)> _scores = new(StringComparer.Ordinal);
    private string? _scoreContext;

    // Lazy batch for the quality sort. A change to the trigger corpus can also change a neighbour's score.
    public IReadOnlyDictionary<string, int> DoctorScores(bool includeCatalog, CancellationToken ct = default)
    {
        lock (_scoresLock)
        {
            var library = SelectSkills(null, null, true, null).ToArray();
            var context = ContentHasher.ComputeFileRevisionHash(JsonSerializer.Serialize(library
                .OrderBy(item => item.CatalogId ?? item.Name, StringComparer.Ordinal)
                .Select(item => new { item.Name, item.Description, item.WhenToUse, item.Scope, item.SourceCategory, item.IsCatalogOnly })));
            if (context != _scoreContext)
            {
                _scores.Clear();
                _scoreContext = context;
            }

            var results = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var item in library)
            {
                ct.ThrowIfCancellationRequested();
                if (item.IsCatalogOnly && !includeCatalog) continue;
                var key = item.IsCatalogOnly ? item.CatalogId ?? item.Name : item.Name;
                try
                {
                    var model = item.IsCatalogOnly ? _catalog.Get(key) : item;
                    if (model is null) continue;
                    // Catalog files have no managed revision. Hash the bundle to notice companion-only edits.
                    var hash = model.IsCatalogOnly || model.Revision == 0 ? ContentHasher.ComputeSemanticHash(model) : "";
                    if (!_scores.TryGetValue(key, out var cached) || cached.Revision != model.Revision || cached.Hash != hash)
                        _scores[key] = cached = (model.Revision, hash, SkillDoctor.Lint(model, library).Score);
                    results[key] = cached.Score;
                }
                catch (Exception error) when (item.IsCatalogOnly && (IsDiskOrInputFailure(error) || error is InvalidDataException))
                {
                    // An unavailable external entry sorts after assessed skills.
                    _scores.Remove(key);
                }
            }
            return results;
        }
    }
}
