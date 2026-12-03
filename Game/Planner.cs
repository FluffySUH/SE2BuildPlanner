using Keen.Game2.Game.DefaultDefinitions;
using Keen.Game2.Simulation.GameSystems.BlockPlacement.Projections;
using Keen.Game2.Simulation.GameSystems.EntityDetection;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.GameSystems.Permissions;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Production.ItemConverters;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.ResourceDistribution.Conveyors;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.ResourceDistribution.Conveyors;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.Game2.Simulation.WorldObjects.Tools;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.ObjectBuilders;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Memory;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2BuildPlanner.Game;

/// <summary>
/// The plan and everything done with it. Runs ONLY on the server scene's tick: the aimed-at block,
/// inventories and crafting queues are all server state there.
/// </summary>
internal static class Planner
{
    /// <summary>One planned block and the components still to be fetched for it.</summary>
    private sealed class Entry
    {
        public required int Id;
        public required string Key;
        public required string Name;
        public required Guid Block;
        public required Vector3D Position;
        public readonly Dictionary<ItemDefinition, FixedPoint> Missing = new();
    }

    private static readonly List<Entry> Plan = new();
    private static readonly HashSet<string> PlannedTargets = new();
    private static int _nextId = 1;

    /// <summary>The plan as it would be saved. Replaced as a whole, so any thread may read it.</summary>
    public static volatile IReadOnlyList<SavedEntry> Snapshot = [];

    public static void Reset()
    {
        Plan.Clear();
        PlannedTargets.Clear();
        Snapshot = [];
    }

    /// <summary>Brings back a saved plan. Parts the game no longer knows are dropped.</summary>
    public static void Restore(IReadOnlyList<SavedEntry> saved)
    {
        foreach (var item in saved)
        {
            int id = _nextId++;
            var entry = new Entry { Id = id, Key = $"saved/{id}", Name = item.Name, Block = item.Block, Position = new Vector3D(item.X, item.Y, item.Z) };
            foreach (var (guid, amount) in item.Missing)
                if (amount > 0 && Singleton<DefinitionManager>.Instance.TryGetDefinition<ItemDefinition>(guid, out var part) && part != null)
                    entry.Missing[part] = (FixedPoint)amount;
            if (entry.Missing.Count == 0)
                continue;
            Plan.Add(entry);
            PlannedTargets.Add(entry.Key);
        }
        if (Plan.Count > 0)
            Publish($"Restored your build plan ({Plan.Count} block{(Plan.Count == 1 ? "" : "s")}).");
    }

    /// <summary>Components still to be fetched, summed over every planned block.</summary>
    private static Dictionary<ItemDefinition, FixedPoint> TotalNeeded()
    {
        var total = new Dictionary<ItemDefinition, FixedPoint>();
        foreach (var entry in Plan)
            foreach (var (item, amount) in entry.Missing)
                total[item] = total.GetValueOrDefault(item) + amount;
        return total;
    }

    private static void Remove(int id)
    {
        int index = Plan.FindIndex(x => x.Id == id);
        if (index < 0)
            return;
        var entry = Plan[index];
        Plan.RemoveAt(index);
        PlannedTargets.Remove(entry.Key);
        Publish($"Removed: {entry.Name}");
    }

    /// <summary>Hands fetched components to the planned blocks, oldest first. Blocks with nothing missing leave the plan.</summary>
    private static void Settle(ItemDefinition item, FixedPoint fetched)
    {
        foreach (var entry in Plan)
        {
            if (fetched <= 0)
                break;
            if (!entry.Missing.TryGetValue(item, out var missing))
                continue;
            var used = FixedPoint.Min(missing, fetched);
            fetched -= used;
            if (missing - used <= 0)
                entry.Missing.Remove(item);
            else
                entry.Missing[item] = missing - used;
        }
        foreach (var done in Plan.Where(x => x.Missing.Count == 0).ToList())
        {
            Plan.Remove(done);
            PlannedTargets.Remove(done.Key);
        }
    }

    public static void Execute(Session server, PlannerRequest request, IdentityId player)
    {
        var command = request.Command;
        if (command == PlannerCommand.Remove)
        {
            Remove(request.EntryId);
            return;
        }
        if (command == PlannerCommand.Clear)
        {
            Reset();
            Publish("Plan cleared.");
            return;
        }
        var provider = FindCharacter(server, player);
        if (provider == null)
        {
            Log.Write("No character found for the local player.");
            return;
        }
        // Drills, guns etc. have their own right-click; welders and grinders don't.
        Entity? tool = provider.Entity.TryGet<ToolsComponent>()?.CurrentTool;
        if (command != PlannerCommand.Deposit && tool != null && !tool.Components.OfType<IntegrityToolComponent>().Any())
        {
            Log.Write("Ignored: the held tool isn't a welder or grinder.");
            if (command != PlannerCommand.Use) // a plain right-click belongs to the tool: no message
                Publish("Hold a welder, a grinder or nothing to use the build planner.");
            return;
        }
        Entity? target = provider.InteractedEntity;
        if (target == null)
        {
            Log.Write($"{command}: not looking at a block within reach.");
            if (command is PlannerCommand.Craft or PlannerCommand.Deposit)
                Publish("No block in reach. Get closer to a conveyor, container or machine and try again.");
            return;
        }

        var projection = target.TryGet<ProjectionSourceComponent>();
        // An area tool plans everything in its sphere. A finished conveyor block still means "use the
        // network", so parts can be fetched with the area welder in hand.
        if (command == PlannerCommand.Use && tool != null && AreaRadius(tool) is float radius && provider.InteractionPoint is Vector3D centre
            && (projection != null || target.TryGet<CubeBlockComponent>() is { } aimed && (aimed.BuildProgress < 1f || !HasConveyor(aimed))))
        {
            PlanArea(server, centre, radius);
            return;
        }
        if (projection != null)
        {
            if (command == PlannerCommand.UseAll)
                PlanWholeProjection(target, projection);
            else if (command == PlannerCommand.Use)
                PlanProjectedBlock(target, projection, provider.CurrentInteraction.ProjectionTargetBlock);
            else
                Publish("That block isn't built yet. Use a finished block on your conveyor network.");
            return;
        }

        var block = target.TryGet<CubeBlockComponent>();
        if (block == null)
            return;
        if (block.BuildProgress < 1f && command is PlannerCommand.Use or PlannerCommand.UseAll)
        {
            PlanUnfinishedBlock(block);
            return;
        }
        UseNetwork(server, command, player, provider.Entity, block);
    }

    // ---- planning -------------------------------------------------------------------------

    private static void PlanProjectedBlock(Entity source, ProjectionSourceComponent projection, ProjectionSourceComponent.ChildRef child)
    {
        var builder = projection.TryGetOB(child);
        var definition = BlockOf(builder);
        if (builder == null || definition == null)
            return;
        bool added = AddTarget(ProjectedKey(source, child.Hierarchy[0], builder), definition, PositionOf(projection.ProjectionData!, source, child.Hierarchy[0], builder), definition.Items);
        Publish(added ? $"Planned: {NameOf(definition)}" : $"{NameOf(definition)} is already in the plan.");
    }

    private static void PlanWholeProjection(Entity source, ProjectionSourceComponent projection)
    {
        var bundle = projection.ProjectionData;
        if (bundle == null)
            return;
        int added = 0;
        var roots = bundle.RootBuilders;
        for (int grid = 0; grid < roots.Length; grid++)
            foreach (var child in roots[grid].TryGetDirectChilds())
                if (BlockOf(child) is CubeBlockDefinition definition && AddTarget(ProjectedKey(source, grid, child), definition, PositionOf(bundle, source, grid, child), definition.Items))
                    added++;
        Publish(added > 0 ? $"Planned the whole projection: {added} block(s) added." : "That projection is already in the plan.");
    }

    private static List<ItemAmount> MissingParts(CubeBlockComponent block)
    {
        var missing = new List<ItemAmount>();
        var buffer = new Buffer<ItemAmount>(32, Allocator.Pool);
        try
        {
            float remaining = 1f;
            block.GetItemsDelta(buffer, ref remaining);
            // Read the buffer itself, never a BufferReference made before the call: a reference caches
            // the storage address and goes stale when the callee grows the buffer.
            for (int i = 0; i < buffer.Count; i++)
                missing.Add(buffer[i]);
        }
        finally
        {
            buffer.Dispose();
        }
        return missing;
    }

    private static void PlanUnfinishedBlock(CubeBlockComponent block)
    {
        var missing = MissingParts(block);
        string name = NameOf(block.Definition);
        if (!missing.Any(m => m.Amount > 0))
            Publish($"{name} has all its parts. It just needs welding.");
        else
            Publish(AddTarget($"{block.Entity.DEntity}", block.Definition, block.Entity.Data.GetWorldTransform().Position, missing) ? $"Planned the rest of: {name}" : $"{name} is already in the plan.");
    }

    private static bool HasConveyor(CubeBlockComponent block) => block.Entity.Components.OfType<ConveyorComponent>().Any();

    /// <summary>Radius of a held area tool, or null for a normal one.</summary>
    private static float? AreaRadius(Entity tool) =>
        tool.Components.OfType<AreaIntegrityToolEntityDetectorComponent>().Any()
            ? (tool.TryGet(AreaIntegrityToolEntityDetectorComponent.AREA_DETECTOR_TAG) as SphereShapeEntityDetectorComponent)?.Definition.QueryRadius
            : null;

    /// <summary>
    /// Plans every unfinished and projected block the area tool would reach. The tool's own block list is
    /// only filled while it is welding, so this repeats its test: occupied cells against the sphere.
    /// </summary>
    private static void PlanArea(Session server, Vector3D centre, float radius)
    {
        int found = 0, added = 0, supplied = 0;
        var reach = new Vector3D(radius, radius, radius);
        var area = new BoundingBoxD(centre - reach, centre + reach);
        foreach (var grid in server.GetEntitiesOfType<CubeGridComponent>())
        {
            var blocks = grid.TryGet<CubeGridComponent>();
            if (blocks == null || !BoundingBoxData.GetWorldAABB(grid).Intersects(area))
                continue;
            var local = new BoundingSphere(CubeGridCoords.WorldToLocal(centre, grid.Data.GetWorldTransform()), radius);
            var size = new Vector3(radius, radius, radius);
            foreach (var block in BlocksIn(blocks, CubeGridCoords.LocalToGrid(new BoundingBox(local.Center - size, local.Center + size))))
            {
                if (block.BuildProgress >= 1f || !Touches(block.GetTransformedOccupiedCellGroups(), local))
                    continue;
                var missing = MissingParts(block);
                if (!missing.Any(m => m.Amount > 0))
                {
                    supplied++; // has every part, just isn't welded all the way
                    continue;
                }
                found++;
                if (AddTarget($"{block.Entity.DEntity}", block.Definition, block.Entity.Data.GetWorldTransform().Position, missing))
                    added++;
            }
        }
        foreach (var candidate in server.SessionComponents.TryGet<GridProjectionsSessionComponent>()?.Projections.ToList() ?? [])
        {
            var bundle = candidate.Source.ProjectionData;
            if (bundle == null || !candidate.AggregatedWorldBoundingBox.Intersects(area))
                continue;
            var origin = candidate.Entity.Data.GetWorldTransform();
            var roots = bundle.RootBuilders;
            for (int grid = 0; grid < roots.Length; grid++)
            {
                var local = new BoundingSphere(CubeGridCoords.WorldToLocal(centre, bundle.GetWorldTransform(grid, origin)), radius);
                foreach (var child in roots[grid].TryGetDirectChilds())
                {
                    if (BlockOf(child) is not CubeBlockDefinition definition || !Touches(definition.GetTransformedOccupiedCellGroups(child.GetChildTransform()), local))
                        continue;
                    found++;
                    if (AddTarget(ProjectedKey(candidate.Entity, grid, child), definition, PositionOf(bundle, candidate.Entity, grid, child), definition.Items))
                        added++;
                }
            }
        }
        Publish(added > 0 ? $"Planned {added} block{(added == 1 ? "" : "s")} in the welder's area."
            : found > 0 ? "Everything in the welder's area is already in the plan."
            : supplied > 0 ? "The blocks in the welder's area have all their parts. They just need welding."
            : "Nothing unfinished in the welder's area.");
    }

    private static List<CubeBlockComponent> BlocksIn(CubeGridComponent grid, BoundingBoxI cells)
    {
        var result = new List<CubeBlockComponent>();
        var buffer = new Buffer<CubeBlockComponent>(64, Allocator.Pool);
        try
        {
            grid.CubeBlockStorage.GetCubeBlocks(cells, buffer);
            for (int i = 0; i < buffer.Count; i++)
                result.Add(buffer[i]);
        }
        finally
        {
            buffer.Dispose();
        }
        return result.Distinct().ToList();
    }

    private static bool Touches(CubeBlockDefinition.OccupiedGridCellsEnumerator groups, BoundingSphere local)
    {
        foreach (var cells in groups)
            if (local.Intersects(CubeGridCoords.GridToLocal(cells)))
                return true;
        return false;
    }

    private static bool AddTarget(string key, CubeBlockDefinition block, Vector3D position, IEnumerable<ItemAmount> items)
    {
        // Same spot and same block: a plan restored from a save, or a projection that has since been started.
        if (PlannedTargets.Contains(key) || Plan.Any(x => x.Block == block.Guid && Vector3D.Distance(in x.Position, in position) < 0.2))
            return false;
        var entry = new Entry { Id = _nextId++, Key = key, Name = NameOf(block), Block = block.Guid, Position = position };
        foreach (var item in items)
            if (item.Amount > 0)
                entry.Missing[item.Item] = entry.Missing.GetValueOrDefault(item.Item) + item.Amount;
        if (entry.Missing.Count == 0)
            return false;
        PlannedTargets.Add(key);
        Plan.Add(entry);
        return true;
    }

    // By position, not child index: indices shift when a projected block gets built.
    private static string ProjectedKey(Entity source, int grid, EntityObjectBuilder block) =>
        $"{source.DEntity}/{grid}/{block.GetChildTransform().Position}";

    private static Vector3D PositionOf(EntityBundle bundle, Entity source, int grid, EntityObjectBuilder block) =>
        WorldTransform.Transform((Vector3D)block.GetChildTransform().Position, bundle.GetWorldTransform(grid, source.Data.GetWorldTransform()));

    private static CubeBlockDefinition? BlockOf(EntityObjectBuilder? builder) =>
        builder?.Definition.TryGetDefinition<CubeBlockComponent, CubeBlockDefinition>();

    // ---- conveyor network -----------------------------------------------------------------

    private static void UseNetwork(Session server, PlannerCommand command, IdentityId player, Entity character, CubeBlockComponent block)
    {
        var conveyor = block.Entity.Components.OfType<ConveyorComponent>().FirstOrDefault();
        if (conveyor == null)
        {
            if (command is PlannerCommand.Craft or PlannerCommand.Deposit)
                Publish($"{NameOf(block.Definition)} isn't part of a conveyor network.");
            return;
        }
        if (Plan.Count == 0 && command != PlannerCommand.Deposit)
        {
            Publish("The plan is empty. Right-click an unbuilt block or projection first.");
            return;
        }
        var permissions = server.SessionComponents.TryGet<PermissionsSessionComponent>();
        if (permissions == null || !permissions.IsFriendly(player, block.Entity))
        {
            Publish("That block doesn't belong to you or your faction.");
            return;
        }
        var system = conveyor.ConveyorSystem;
        var nodes = NodesOf(system, conveyor);
        if (nodes.Length == 0)
        {
            Publish($"{NameOf(block.Definition)} isn't connected to anything.");
            return;
        }
        if (command == PlannerCommand.Craft)
            Craft(permissions, player, system, nodes);
        else if (command == PlannerCommand.Deposit)
            Deposit(permissions, player, character, system, nodes, block);
        else
            Withdraw(permissions, player, character, system, nodes);
    }

    /// <summary>Network nodes to search from. Plain pipes aren't nodes themselves: use the two ends of their line.</summary>
    private static int[] NodesOf(ConveyorSystemComponent system, ConveyorComponent conveyor)
    {
        if (!conveyor.IsRegistered)
            return [];
        if (system.ConveyorGraph.TryGetNodeIndices(conveyor.Entity.DEntity, out var own) && own.Count > 0)
            return own.ToArray();
        if (!conveyor.IsConveyorLine || ConveyorElementTranslator.TraverseFromConveyorLineSegment(system, conveyor) is not { } line || !line.IsPathEnabled)
            return [];
        return [ConveyorElementTranslator.GetNodeId(line, system.ConveyorGraph, true), ConveyorElementTranslator.GetNodeId(line, system.ConveyorGraph, false)];
    }

    /// <summary>Inventories whose contents can reach the clicked block (or, with <paramref name="towards"/>, that it can send to), honouring conveyor filters for the item.</summary>
    private static List<InventoryComponent> Reachable(PermissionsSessionComponent permissions, IdentityId player,
        ConveyorSystemComponent system, int[] nodes, ItemDefinition? item, bool towards = false)
    {
        var result = new HashSet<InventoryComponent>(ReferenceEqualityComparer.Instance);
        foreach (int node in nodes)
            foreach (var inventory in ConveyorSystemComponent.IterateReachableInventories(node, system, item, followEdgeDirection: towards, mustContainTheItem: false))
                result.Add(inventory);
        return result.Where(i => permissions.IsFriendly(player, i.Entity)).ToList();
    }

    private static ItemConverterComponent? ConverterOf(InventoryComponent inventory) =>
        inventory.Entity.Components.OfType<ItemConverterComponent>().FirstOrDefault();

    /// <summary>Items waiting to be used by a machine are not stock.</summary>
    private static bool IsStock(InventoryComponent inventory) => ConverterOf(inventory)?.InputInventory != inventory;

    private static void Withdraw(PermissionsSessionComponent permissions, IdentityId player, Entity character,
        ConveyorSystemComponent system, int[] nodes)
    {
        if (character.TryGet("Inventory") is not InventoryComponent backpack)
        {
            Log.Write("Character has no 'Inventory' component.");
            return;
        }
        var taken = new List<string>();
        bool full = false;
        foreach (var (item, amount) in TotalNeeded())
        {
            FixedPoint left = amount;
            foreach (var inventory in Reachable(permissions, player, system, nodes, item))
            {
                if (left <= 0)
                    break;
                if (inventory == backpack || !IsStock(inventory))
                    continue;
                FixedPoint available = inventory.CountItem(item);
                if (available <= 0)
                    continue;
                FixedPoint wanted = FixedPoint.Min(left, available);
                FixedPoint moved = inventory.TransferByDef(backpack, item, null, wanted, true);
                left -= moved;
                if (moved < wanted)
                {
                    full = true;
                    break;
                }
            }
            if (left < amount)
            {
                taken.Add($"{Format(amount - left)} {NameOf(item)}");
                Settle(item, amount - left);
            }
        }
        string message = taken.Count > 0 ? "Took " + string.Join(", ", taken) + "." : "Nothing from the plan is in storage here.";
        if (full)
            message = (taken.Count > 0 ? message + " " : "") + "Your inventory is full.";
        if (Plan.Count == 0)
        {
            message += " You have everything in the plan.";
        }
        else if (!full)
            message += " Shift + right-click to craft the rest.";
        Publish(message);
    }

    /// <summary>
    /// Stores everything except what the game's own deposit keeps (tools, weapons, ammo, consumables,
    /// datapads). Order: the clicked block, this grid, then linked grids; biggest storage first.
    /// Crafting machines are never filled.
    /// </summary>
    private static void Deposit(PermissionsSessionComponent permissions, IdentityId player, Entity character,
        ConveyorSystemComponent system, int[] nodes, CubeBlockComponent clicked)
    {
        if (character.TryGet("Inventory") is not InventoryComponent backpack)
        {
            Log.Write("Character has no 'Inventory' component.");
            return;
        }
        var keep = Singleton<DefinitionManager>.Instance.GetConfiguration<InventoryConfiguration>().EssentialItems;
        var carried = new HashSet<ItemDefinition>();
        foreach (var stack in backpack.Items)
            if (stack.Definition != null && stack.Amount > 0 && !keep.Contains(stack.Definition))
                carried.Add(stack.Definition);
        if (carried.Count == 0)
        {
            Publish("Nothing left to store. Tools, ammo and consumables stay with you.");
            return;
        }
        var stored = new List<string>();
        var leftOver = new List<string>();
        foreach (var item in carried)
        {
            FixedPoint before = backpack.CountItem(item);
            var targets = Reachable(permissions, player, system, nodes, item, towards: true)
                .Where(i => i != backpack && ConverterOf(i) == null)
                .OrderByDescending(i => i.Entity == clicked.Entity)
                .ThenByDescending(i => i.ConveyorSystem == system)
                .ThenByDescending(i => i.Mass.Max);
            foreach (var target in targets)
            {
                FixedPoint left = backpack.CountItem(item);
                if (left <= 0)
                    break;
                backpack.TransferByDef(target, item, null, left, true);
            }
            FixedPoint after = backpack.CountItem(item);
            if (after < before)
                stored.Add($"{Format(before - after)} {NameOf(item)}");
            if (after > 0)
                leftOver.Add($"{Format(after)} {NameOf(item)}");
        }
        string message = stored.Count > 0 ? "Stored " + string.Join(", ", stored) + "." : "";
        if (leftOver.Count > 0)
            message += (message.Length > 0 ? " " : "") + "No room for " + string.Join(", ", leftOver) + ".";
        Publish(message);
    }

    private static void Craft(PermissionsSessionComponent permissions, IdentityId player, ConveyorSystemComponent system, int[] nodes)
    {
        var converters = Reachable(permissions, player, system, nodes, null)
            .Select(ConverterOf).OfType<ItemConverterComponent>().Distinct().ToList();
        if (converters.Count == 0)
        {
            Publish("No crafting machines are connected to that block.");
            return;
        }
        var queued = new List<string>();
        var impossible = new List<string>();
        int covered = 0;
        var needed = TotalNeeded();
        var storage = new Dictionary<ItemDefinition, double>();
        double InStorage(ItemDefinition item)
        {
            if (!storage.TryGetValue(item, out double amount))
                storage[item] = amount = Reachable(permissions, player, system, nodes, item).Where(IsStock).Sum(i => (double)i.CountItem(item));
            return amount;
        }
        var shortages = CraftMath.Solve(needed.ToDictionary(n => n.Key, n => (double)n.Value), InStorage,
            item => converters.Sum(c => (double)AlreadyQueued(c, item)),
            item => StillConsumed(converters, item),
            item => converters.Where(IsRunning).Select(c => RecipeFor(c, item)).FirstOrDefault(r => r != null) is { } recipe
                ? new CraftMath.Recipe<ItemDefinition>((double)OutputOf(recipe, item), recipe.Inputs.Select(i => (i.Item, (double)i.Amount)).ToList())
                : null);
        covered = needed.Count - shortages.Count;
        foreach (var (item, shortage) in shortages)
        {
            var missing = (FixedPoint)shortage;
            var able = converters
                .Select(c => (Converter: c, Recipe: RecipeFor(c, item)))
                .Where(x => x.Recipe != null && IsRunning(x.Converter))
                .OrderBy(x => x.Converter.Data.Get<ItemConverterComponent.ConversionQueueData>().ConversionQueue.Count)
                .ToList();
            FixedPoint ordered = 0;
            for (int i = 0; i < able.Count && ordered < missing; i++)
            {
                // Split what's left evenly over the machines that haven't been asked yet.
                FixedPoint perRun = OutputOf(able[i].Recipe!, item);
                int runs = (int)FixedPoint.Ceiling((missing - ordered) / (able.Count - i) / perRun);
                if (runs > 0 && able[i].Converter.TryEnqueueRecipe(able[i].Recipe!, runs))
                    ordered += perRun * runs;
            }
            if (ordered > 0)
                queued.Add($"{Format(ordered)} {NameOf(item)}");
            if (ordered < missing)
                impossible.Add($"{Format(missing - ordered)} {NameOf(item)}");
        }
        var parts = new List<string>();
        if (queued.Count > 0)
            parts.Add("Queued " + string.Join(", ", queued) + ".");
        if (covered > 0)
            parts.Add(covered == needed.Count ? "Everything is already in storage or being crafted." : $"{covered} item type(s) already in storage or queued.");
        if (impossible.Count > 0)
            parts.Add("Can't craft here: " + string.Join(", ", impossible) + " (no running machine for it, or its queue is full).");
        // Extra information only: a problem here must not hide what was queued.
        try
        {
            var waiting = WaitingFor(converters, needed.Keys, item => (FixedPoint)InStorage(item));
            if (waiting.Count > 0)
                parts.Add("Queued but waiting for materials: " + string.Join("; ", waiting) + ".");
        }
        catch (Exception ex)
        {
            Log.Write($"Material check failed: {ex}");
        }
        Publish(string.Join(" ", parts));
    }

    /// <summary>
    /// Planned items that sit in a queue because an ingredient is nowhere: not in the machine, not in
    /// storage and not being made. The game keeps such entries queued until the material turns up.
    /// </summary>
    private static List<string> WaitingFor(List<ItemConverterComponent> converters, IEnumerable<ItemDefinition> items, Func<ItemDefinition, FixedPoint> inStorage)
    {
        var result = new List<string>();
        foreach (var item in items)
        {
            var lacking = new HashSet<ItemDefinition>();
            foreach (var converter in converters)
                foreach (var entry in converter.Data.Get<ItemConverterComponent.ConversionQueueData>().ConversionQueue)
                {
                    var recipe = entry.Recipe.Value;
                    if (entry.Requester.HasValue || OutputOf(recipe, item) <= 0)
                        continue;
                    foreach (var input in recipe.Inputs)
                        if (converter.InputInventory.CountItem(input.Item) + inStorage(input.Item) < input.Amount && !converters.Any(c => IsMaking(c, input.Item)))
                            lacking.Add(input.Item);
                }
            if (lacking.Count > 0)
                result.Add($"{NameOf(item)} needs {string.Join(", ", lacking.Select(NameOf))}");
        }
        return result;
    }

    private static bool IsMaking(ItemConverterComponent converter, ItemDefinition item) =>
        converter.Data.TryGet<ItemConverterComponent.ConversionQueueItem>(out var current) && OutputOf(current.Recipe.Value, item) > 0;

    private static bool IsRunning(ItemConverterComponent converter) => !converter.Data.Has<DisabledTag>();

    /// <summary>
    /// How much of an item the queues will still take from storage: every queued run's ingredients, less what
    /// the machines already hold and less what machines are making for each other.
    /// </summary>
    private static double StillConsumed(List<ItemConverterComponent> converters, ItemDefinition item)
    {
        double total = 0;
        foreach (var converter in converters)
        {
            double wanted = 0;
            if (converter.Data.TryGet<ItemConverterComponent.ConversionQueueItem>(out var current))
                Count(current);
            foreach (var entry in converter.Data.Get<ItemConverterComponent.ConversionQueueData>().ConversionQueue)
                Count(entry);
            total += Math.Max(0, wanted - (double)converter.InputInventory.CountItem(item));

            void Count(ItemConverterComponent.ConversionQueueItem entry)
            {
                foreach (var input in entry.Recipe.Value.Inputs)
                    if (input.Item == item)
                        wanted += (double)input.Amount * entry.Times;
                if (entry.Requester.HasValue)
                    total -= (double)OutputOf(entry.Recipe.Value, item) * entry.Times;
            }
        }
        return Math.Max(0, total);
    }

    private static ItemRecipeDefinition? RecipeFor(ItemConverterComponent converter, ItemDefinition item)
    {
        foreach (var category in converter.Definition.RecipeDefinitions.Values)
            foreach (var group in category)
                foreach (var recipe in group.Recipes)
                    if (OutputOf(recipe, item) > 0)
                        return recipe;
        return null;
    }

    private static FixedPoint OutputOf(ItemRecipeDefinition recipe, ItemDefinition item)
    {
        foreach (var output in recipe.Outputs)
            if (output.Item == item)
                return output.Amount;
        return 0;
    }

    /// <summary>Player-ordered crafts of this item. Entries with a Requester are another machine's ingredients.</summary>
    private static FixedPoint AlreadyQueued(ItemConverterComponent converter, ItemDefinition item)
    {
        FixedPoint total = 0;
        if (converter.Data.TryGet<ItemConverterComponent.ConversionQueueItem>(out var current) && !current.Requester.HasValue)
            total += OutputOf(current.Recipe.Value, item) * current.Times;
        foreach (var entry in converter.Data.Get<ItemConverterComponent.ConversionQueueData>().ConversionQueue)
            if (!entry.Requester.HasValue)
                total += OutputOf(entry.Recipe.Value, item) * entry.Times;
        return total;
    }

    // ---- helpers --------------------------------------------------------------------------

    private static InteractedEntityProviderServerComponent? FindCharacter(Session server, IdentityId player)
    {
        InteractedEntityProviderServerComponent? best = null;
        foreach (var entity in server.GetEntitiesOfType<InteractedEntityProviderServerComponent>())
        {
            var candidate = entity.TryGet<InteractedEntityProviderServerComponent>();
            if (candidate == null || entity.Components.OfType<OwnershipComponent>().FirstOrDefault()?.Owner != player)
                continue;
            if (best == null || candidate.InteractedEntity != null)
                best = candidate;
        }
        return best;
    }

    public static void Publish(string? message)
    {
        if (message != null)
            Log.Write(message);
        var rows = Plan.Select(x => new PlanRow(x.Id, x.Name,
            string.Join(", ", x.Missing.Select(m => $"{Format(m.Value)} {NameOf(m.Key)}")))).ToList();
        Snapshot = Plan.Select(x => new SavedEntry(x.Block, x.Name, x.Position.X, x.Position.Y, x.Position.Z,
            x.Missing.ToDictionary(m => m.Key.Guid, m => (double)m.Value))).ToList();
        PlanHud.Show(rows, message);
    }

    private static string Format(FixedPoint amount) => ((double)amount).ToString("0.##");
    private static string NameOf(ItemDefinition item) => item.DisplayName.EvaluateText();
    private static string NameOf(CubeBlockDefinition block) => block.LocalizableBlockTypeDisplayName.EvaluateText();
}