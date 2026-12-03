namespace SE2BuildPlanner;

/// <summary>
/// Works out what to craft so that a planned part used up by another craft is made twice: once for the
/// plan, once for that craft. Plain numbers only, no game types.
/// </summary>
internal static class CraftMath
{
    private const double Epsilon = 1e-6;
    private const int MaxDepth = 16;

    /// <summary>One run of a recipe: how much of the item it makes, and from what.</summary>
    public sealed record Recipe<T>(double Output, IReadOnlyList<(T Item, double Amount)> Inputs);

    /// <summary>
    /// Returns the amounts still to be ordered, parts made from other parts first.
    /// <paramref name="queued"/> is what the player already ordered; <paramref name="consuming"/> is what
    /// everything already queued will still take out of storage.
    /// </summary>
    public static List<(T Item, double Missing)> Solve<T>(IReadOnlyDictionary<T, double> need, Func<T, double> stock,
        Func<T, double> queued, Func<T, double> consuming, Func<T, Recipe<T>?> recipeOf) where T : notnull
    {
        var depths = new Dictionary<T, int>();
        var extra = new Dictionary<T, double>();  // planned parts eaten by the orders below
        var spare = new Dictionary<T, double>();  // unplanned ingredients left in storage
        var result = new List<(T, double)>();

        // Consumers before their ingredients, so every ingredient's extra demand is known when its turn comes.
        foreach (var item in need.Keys.OrderByDescending(i => Depth(i, 0)).ToList())
        {
            double missing = need[item] + extra.GetValueOrDefault(item) + Math.Max(0, consuming(item)) - stock(item) - queued(item);
            if (missing <= Epsilon)
                continue;
            result.Add((item, missing));
            if (recipeOf(item) is { } recipe)
                Consume(recipe, Runs(missing, recipe), 0);
        }
        return result;

        int Depth(T item, int level)
        {
            if (depths.TryGetValue(item, out int known))
                return known;
            if (level > MaxDepth || recipeOf(item) is not { } recipe)
                return 0;
            depths[item] = 0; // breaks loops such as A from B from A
            int depth = 0;
            foreach (var (input, _) in recipe.Inputs)
                depth = Math.Max(depth, 1 + Depth(input, level + 1));
            return depths[item] = depth;
        }

        void Consume(Recipe<T> recipe, int runs, int level)
        {
            foreach (var (input, amount) in recipe.Inputs)
            {
                double used = amount * runs;
                if (need.ContainsKey(input))
                {
                    extra[input] = extra.GetValueOrDefault(input) + used;
                    continue;
                }
                // Not planned: machines order it themselves, but making it can eat planned parts too.
                if (!spare.TryGetValue(input, out double left))
                    left = Math.Max(0, stock(input) - Math.Max(0, consuming(input)));
                double shortage = used - left;
                spare[input] = Math.Max(0, left - used);
                if (shortage > Epsilon && level < MaxDepth && recipeOf(input) is { } inner)
                    Consume(inner, Runs(shortage, inner), level + 1);
            }
        }
    }

    public static int Runs<T>(double amount, Recipe<T> recipe) => (int)Math.Ceiling(amount / recipe.Output - Epsilon);
}
