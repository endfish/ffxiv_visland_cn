using System;
using System.Collections.Generic;
using System.Linq;
using visland.Helpers;
using static visland.Workshop.WorkshopSolver;

namespace visland.Workshop;

internal sealed class NextWeekFavourPlanner(IReadOnlyDictionary<uint, NextWeekFavourPlanner.Craft> crafts, Func<uint, uint, bool> isLinked, uint[] favourIds) {
    internal readonly record struct Craft(uint Id, int Hours, float Value);
    internal sealed record Plan(Recs Original, Recs Schedule, uint[] FavourIds, int[] Projected) {
        public bool Complete => FavourIntegration.FavourTargets.Select((target, i) => Projected[i] >= target).All(met => met);
    }

    private readonly record struct Counts(int Four, int Six, int Eight) {
        public int Total => Four + Six + Eight;
        public Counts Add(Counts other) => new(Four + other.Four, Six + other.Six, Eight + other.Eight);
        public Counts Cap() => new(Math.Min(Four, FavourIntegration.FavourTargets[0]),
            Math.Min(Six, FavourIntegration.FavourTargets[1]), Math.Min(Eight, FavourIntegration.FavourTargets[2]));
        public Counts Credit(int index, int quantity) => index switch {
            0 => this with { Four = Four + quantity },
            1 => this with { Six = Six + quantity },
            2 => this with { Eight = Eight + quantity },
            _ => this,
        };
    }

    private sealed record DayPath(SlotRec Slot, DayPath? Previous);
    private readonly record struct Choice(Counts Quantities, int RetainedHours, int NewHours, float Value, DayPath? Path);
    private sealed record Allocation(Choice Choice, Allocation? Previous);
    private readonly record struct Week(int RetainedThirdHours, int RetainedFourthHours, int NewHours, float Value, Allocation? Path);

    public Plan Build(Recs source, int[] delivered, bool reserveFourth) {
        var original = new Recs();
        foreach (var (cycle, day) in source.Enumerate()) {
            var expanded = new DayRec();
            foreach (var (_, workshop) in day.Enumerate(4)) {
                Validate(workshop);
                expanded.Workshops.Add(new WorkshopRec { Slots = [.. workshop.Slots.OrderBy(s => s.Slot)] });
            }
            if (expanded.Workshops.Count != 4)
                throw new InvalidOperationException(Loc.Tr("The base schedule has too many workshops.", "基础排班的工坊数超出范围。"));
            if (reserveFourth && day.Workshops.Count == 1)
                expanded.Workshops[3] = new WorkshopRec();
            original.Add(cycle, expanded);
        }
        if (original.Empty)
            throw new InvalidOperationException(Loc.Tr("Load a base schedule first.", "请先加载一份基础排班。"));

        // Workshops 1–2 and workshop 3 before the last production day stay fixed.
        var lastDay = original.Schedules[^1];
        var fixedCounts = new Counts(delivered[0], delivered[1], delivered[2]);
        foreach (var day in original.Schedules) {
            foreach (var workshop in day.Workshops.Take(day == lastDay ? 2 : 3))
                fixedCounts = fixedCounts.Add(Count(workshop));
        }

        var states = new Dictionary<Counts, Week> { [fixedCounts.Cap()] = default };
        foreach (var day in original.Schedules)
            states = Extend(states, Options(day.Workshops[3]), third: false);

        var lastThird = lastDay.Workshops[2];
        var existingThird = AsChoice(lastThird);
        var withThird = Extend(states, [existingThird], third: true);
        var full = new Counts(FavourIntegration.FavourTargets[0], FavourIntegration.FavourTargets[1], FavourIntegration.FavourTargets[2]);
        if (!withThird.ContainsKey(full))
            withThird = Extend(states, Options(lastThird), third: true);

        var best = withThird.OrderByDescending(s => s.Key.Total)
            .ThenByDescending(s => s.Value.RetainedThirdHours)
            .ThenByDescending(s => s.Value.RetainedFourthHours)
            .ThenBy(s => s.Value.NewHours)
            .ThenByDescending(s => s.Value.Value).First().Value;
        var allocation = best.Path!;
        var schedule = new Recs();
        var fourth = new Stack<WorkshopRec>();
        for (var path = allocation.Previous; path != null; path = path.Previous)
            fourth.Push(ToWorkshop(path.Choice));

        var projected = new Counts(delivered[0], delivered[1], delivered[2]);
        foreach (var (cycle, day) in original.Enumerate()) {
            var plannedDay = new DayRec { Workshops = [.. day.Workshops] };
            plannedDay.Workshops[3] = fourth.Pop();
            if (day == lastDay)
                plannedDay.Workshops[2] = ToWorkshop(allocation.Choice);
            foreach (var workshop in plannedDay.Workshops)
                projected = projected.Add(Count(workshop));
            schedule.Add(cycle, plannedDay);
        }
        return new(original, schedule, (uint[])favourIds.Clone(), [projected.Four, projected.Six, projected.Eight]);
    }

    private static Dictionary<Counts, Week> Extend(Dictionary<Counts, Week> states, IEnumerable<Choice> options, bool third) {
        var result = new Dictionary<Counts, Week>();
        foreach (var option in options) {
            foreach (var (counts, week) in states) {
                var total = counts.Add(option.Quantities).Cap();
                var retainedThird = week.RetainedThirdHours + (third ? option.RetainedHours : 0);
                var retainedFourth = week.RetainedFourthHours + (third ? 0 : option.RetainedHours);
                var newHours = week.NewHours + option.NewHours;
                var value = week.Value + option.Value;
                if (result.TryGetValue(total, out var previous)
                    && (retainedThird, retainedFourth, -newHours, value).CompareTo((previous.RetainedThirdHours, previous.RetainedFourthHours, -previous.NewHours, previous.Value)) <= 0)
                    continue;
                result[total] = new(retainedThird, retainedFourth, newHours, value, new(option, week.Path));
            }
        }
        return result;
    }

    private IEnumerable<Choice> Options(WorkshopRec baseline) {
        // Filler crafts with the same duration and links to retained or requested crafts
        // are interchangeable for reaching the favour targets.
        var linkTargets = favourIds.Concat(baseline.Slots.Select(s => s.CraftObjectId)).Distinct().ToArray();
        int LinkMask(Craft craft) => linkTargets.Select((id, bit) => isLinked(craft.Id, id) ? 1 << bit : 0).Sum();
        var candidates = crafts.Values.Where(c => !favourIds.Contains(c.Id) && c.Hours is 4 or 6 or 8)
            .GroupBy(c => (c.Hours, Links: LinkMask(c)))
            .Select(g => g.OrderByDescending(c => c.Value).ThenBy(c => c.Id).First())
            .Concat(favourIds.Select(id => crafts[id])).ToArray();
        var existingSlots = baseline.Slots.ToDictionary(s => s.Slot, s => s.CraftObjectId);

        // An hour with a gap clears the previous craft for conservative efficiency accounting.
        var states = Enumerable.Range(0, 25).Select(_ => new Dictionary<(Counts, uint), Choice>()).ToArray();
        states[0][default] = default;
        for (var hour = 0; hour < 24; ++hour) {
            existingSlots.TryGetValue(hour, out var existingId);
            var hasExtraCraft = existingId != 0 && !candidates.Any(c => c.Id == existingId);
            foreach (var ((_, previousId), choice) in states[hour]) {
                KeepBest(states[hour + 1], 0, choice, 0, 0, 0, 0, null);
                foreach (var craft in candidates)
                    AddCraft(craft, hour, previousId, existingId, choice);
                if (hasExtraCraft)
                    AddCraft(crafts[existingId], hour, previousId, existingId, choice);
            }
        }
        var bestByCounts = new Dictionary<(Counts, uint), Choice>();
        foreach (var choice in states[24].Values)
            KeepBest(bestByCounts, 0, choice, 0, 0, 0, 0, null);
        return bestByCounts.Values;

        void AddCraft(Craft craft, int hour, uint previousId, uint existingId, Choice choice) {
            if (hour + craft.Hours > 24)
                return;
            var quantity = previousId != 0 && isLinked(previousId, craft.Id) ? 2 : 1;
            var retained = craft.Id == existingId ? craft.Hours : 0;
            KeepBest(states[hour + craft.Hours], craft.Id, choice, retained, craft.Hours - retained,
                craft.Value * quantity, quantity, new SlotRec(hour, craft.Id));
        }
    }

    private void KeepBest(Dictionary<(Counts, uint), Choice> states, uint previousId, Choice choice, int retained, int newHours, float value, int quantity, SlotRec? slot) {
        var counts = slot.HasValue ? choice.Quantities.Credit(Array.IndexOf(favourIds, slot.Value.CraftObjectId), quantity).Cap() : choice.Quantities;
        retained += choice.RetainedHours;
        newHours += choice.NewHours;
        value += choice.Value;
        var key = (counts, previousId);
        if (states.TryGetValue(key, out var previous) && (retained, -newHours, value).CompareTo((previous.RetainedHours, -previous.NewHours, previous.Value)) <= 0)
            return;
        states[key] = new(counts, retained, newHours, value, slot.HasValue ? new(slot.Value, choice.Path) : choice.Path);
    }

    private Counts Count(WorkshopRec workshop) {
        var counts = new Counts();
        uint previous = 0;
        var end = 0;
        foreach (var slot in workshop.Slots) {
            var quantity = end == slot.Slot && previous != 0 && isLinked(previous, slot.CraftObjectId) ? 2 : 1;
            counts = counts.Credit(Array.IndexOf(favourIds, slot.CraftObjectId), quantity);
            previous = slot.CraftObjectId;
            end = slot.Slot + crafts[previous].Hours;
        }
        return counts;
    }

    private Choice AsChoice(WorkshopRec workshop) {
        var hours = 0;
        DayPath? path = null;
        foreach (var slot in workshop.Slots) {
            hours += crafts[slot.CraftObjectId].Hours;
            path = new(slot, path);
        }
        return new(Count(workshop).Cap(), hours, 0, 0, path);
    }

    private static WorkshopRec ToWorkshop(Choice choice) {
        var result = new WorkshopRec();
        for (var path = choice.Path; path != null; path = path.Previous)
            result.Slots.Add(path.Slot);
        result.Slots.Reverse();
        return result;
    }

    private void Validate(WorkshopRec workshop) {
        var end = 0;
        foreach (var slot in workshop.Slots.OrderBy(s => s.Slot)) {
            if (!crafts.TryGetValue(slot.CraftObjectId, out var craft))
                throw new InvalidOperationException(Loc.Format("Craft {0} is unavailable on this island.", "当前无人岛无法制作工艺 {0}。", slot.CraftObjectId));
            if (slot.Slot < end || slot.Slot + craft.Hours > 24)
                throw new InvalidOperationException(Loc.Tr("The base schedule contains overlapping or invalid slots.", "基础排班包含重叠或超出周期的时段。"));
            end = slot.Slot + craft.Hours;
        }
    }
}
