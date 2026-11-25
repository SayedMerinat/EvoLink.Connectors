using System.ComponentModel;
using System.Globalization;
using EvoLink.Connectors.Common;
using Ortolan.Core.Models;
using Ortolan.Core.Modules;
using Ortolan.Core.Pipeline;
using Ortolan.Core.Serialization;

namespace EvoLink.Connectors.Transformers
{
    /// <summary>
    /// Sorts the entities of the flow on one or more properties. The sort is stable: entities with equal values keep
    /// their order. Useful before a synchroniser whose key appears on several source rows, since the first row of a key
    /// is the one synchronised (for example, the Alltron row before the ALSO row of the same product).
    /// <para>
    /// Missing or empty values come last. Text is compared ignoring case. With <see cref="Numeric"/>, values are compared as
    /// numbers (invariant culture, "14.0" &gt; "3.0"), and non-numeric values come after the numbers, compared as text.
    /// </para>
    /// </summary>
    [OrtolanType("sort")]
    [Description("Trie les entités sur une ou plusieurs propriétés (tri stable) : à placer avant un synchroniser dont la clé revient sur plusieurs lignes, la première ligne d'une clé étant celle synchronisée.")]
    public class SortProcessor : ProcessorModule
    {
        [Description("Propriétés de tri, dans l'ordre de priorité.")]
        public List<string> By { get; set; } = [];

        [Description("Ordre décroissant (les valeurs vides restent à la fin).")]
        public bool Descending { get; set; }

        [Description("Compare les valeurs comme des nombres (\"14.0\" après \"3.0\") au lieu de textes.")]
        public bool Numeric { get; set; }

        public override Task<List<Entity>> ProcessAsync(List<Entity> entities, JobContext context)
        {
            ConnectorGuard.Required(DisplayName, ("by", By));

            var comparer = new EntityComparer(By, Descending, Numeric);
            return Task.FromResult(entities.Order(comparer).ToList());
        }

        private sealed class EntityComparer(List<string> by, bool descending, bool numeric) : IComparer<Entity>
        {
            public int Compare(Entity? x, Entity? y)
            {
                foreach (var property in by)
                {
                    var result = CompareValues(Value(x, property), Value(y, property));
                    if (result != 0)
                        return result;
                }

                return 0;
            }

            private static string? Value(Entity? entity, string property)
                => entity is not null && entity.Has(property) && Helpers.Text(entity[property]) is { Length: > 0 } text ? text : null;

            private int CompareValues(string? a, string? b)
            {
                // Empty values last, whatever the direction.
                if (a is null || b is null)
                    return a is null ? (b is null ? 0 : 1) : -1;

                int result;
                if (numeric)
                {
                    var na = double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var da);
                    var nb = double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var db);
                    if (na != nb)
                        return na ? -1 : 1; // numbers before texts, whatever the direction
                    result = na ? da.CompareTo(db) : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    result = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
                }

                return descending ? -result : result;
            }
        }
    }
}
