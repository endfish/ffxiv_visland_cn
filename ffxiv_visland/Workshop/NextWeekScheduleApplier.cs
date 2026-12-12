using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using System;
using System.Collections.Generic;
using System.Linq;
using visland.Helpers;
using static visland.Workshop.WorkshopSolver;

namespace visland.Workshop;

internal static unsafe class NextWeekScheduleApplier {
    private record struct Entry(int Cycle, int Workshop, SlotRec Slot);
    private const int ScheduleRequestPending = 1;
    private const int ScheduleResponseReceived = 2;

    public static IEnumerable<bool> Apply(Recs schedule, Func<uint, int> duration, Action<int> checkingCycle) {
        var (agent, initialCycle) = GetAgent();
        var week = WorkshopUtils.CurrentWeek().index;
        var toAdd = new List<Entry>();
        try {
            foreach (var step in WaitForSchedule(agent))
                yield return false;
            var restDays = ReadRestDays(agent);
            // Read all seven next-week cycles before making any changes. Existing matching entries
            // can be reused, but extra entries can affect both capacity and efficiency accounting.
            var byCycle = schedule.Enumerate().ToDictionary(d => d.cycle, d => d.rec);
            if ((restDays & schedule.CyclesMask) != 0)
                throw new InvalidOperationException(Loc.Format(
                    "The plan uses existing rest cycles ({0}). Set next week's rest days to match the base schedule first.",
                    "方案与游戏里下周的休息日冲突（{0}）。请先把休息日调成与基础排班一致。",
                    ScheduleApplier.FormatCycleMask(restDays & schedule.CyclesMask)));

            for (var cycle = 1; cycle <= 7; ++cycle) {
                if ((restDays & (1u << (cycle - 1))) != 0)
                    continue;

                checkingCycle(cycle);
                var gameCycle = cycle + 6;
                foreach (var step in WaitForCycle(agent, gameCycle))
                    yield return false;

                var plannedDay = byCycle.GetValueOrDefault(cycle);
                for (var workshop = 0; workshop < 4; ++workshop) {
                    var target = plannedDay?.Workshops[workshop].Slots ?? [];
                    var pending = GetMissingSlots(agent, workshop, target, duration);
                    if (pending == null)
                        throw new InvalidOperationException(Loc.Format(
                            "Cycle {0}, workshop {1} already has different entries. Remove the conflicting entries in the game, then apply again.",
                            "下周第 {0} 周期、第 {1} 工坊已有不同条目。请在游戏里移除冲突条目后再应用。", cycle, workshop + 1));
                    toAdd.AddRange(pending.Select(slot => new Entry(gameCycle, workshop, slot)));
                }
                yield return false;
            }

            if (WorkshopUtils.CurrentWeek().index != week || ReadRestDays(agent) != restDays)
                throw new InvalidOperationException(Loc.Tr("The week or rest days changed. Generate a new plan first.", "周次或休息日已变化，请先重新规划。"));

            foreach (var entry in toAdd)
                WorkshopUtils.ScheduleItemToWorkshop(entry.Slot.CraftObjectId, entry.Slot.Slot, entry.Cycle, entry.Workshop);
        }
        finally {
            RestoreCycle(agent, initialCycle);
        }

        Service.ChatGui.Print(toAdd.Count == 0
            ? Loc.Tr("Next week's agenda already matches the plan.", "游戏里的下周排班与方案一致。")
            : Loc.Format("Submitted {0} workshop entries for next week. Check the in-game agenda to confirm.",
                "已提交下周 {0} 条工坊排班，请在游戏日程中核对。", toAdd.Count), Plugin.Name);
    }

    private static IEnumerable<bool> WaitForSchedule(nint agent) {
        var deadline = Environment.TickCount64 + 2_500;
        while (true) {
            var state = ReadCycleState(agent);
            if (HasScheduleData(state.UpdateState, state.Flags1, state.Flags2))
                yield break;
            if (Environment.TickCount64 >= deadline) {
                Service.Log.Warning($"Workshop agenda not ready (displayed={state.Cycle}, update={state.UpdateState}, flags1=0x{(byte)state.Flags1:X2}, flags2=0x{(byte)state.Flags2:X2})");
                throw new InvalidOperationException(Loc.Tr("The workshop agenda did not load. Reopen it and try applying again.", "工坊日程尚未加载，请重新打开工坊排班后再试。"));
            }
            yield return false;
        }
    }

    private static IEnumerable<bool> WaitForCycle(nint agent, int cycle) {
        var deadline = Environment.TickCount64 + 2_500;
        if (SelectCycle(agent, cycle))
            yield return false;

        while (true) {
            var state = ReadCycleState(agent);
            // Selection can update on the next UI tick. Do not read the previous cycle's slots.
            if (state.Cycle == cycle && IsCycleReadable(state.UpdateState, state.Flags1, state.Flags2))
                yield break;

            if (Environment.TickCount64 >= deadline) {
                Service.Log.Warning($"Workshop cycle {cycle} did not become readable (displayed={state.Cycle}, update={state.UpdateState}, flags1=0x{(byte)state.Flags1:X2}, flags2=0x{(byte)state.Flags2:X2})");
                throw new InvalidOperationException(Loc.Format(
                    "Could not read {0} cycle {1}. Reopen the workshop agenda and try applying again.",
                    "无法读取{0}第 {1} 周期的日程。请重新打开工坊排班，再试一次应用。",
                    cycle >= 7 ? Loc.Tr("next week's", "下周") : Loc.Tr("this week's", "本周"), cycle % 7 + 1));
            }
            yield return false;
        }
    }

    internal static List<SlotRec>? MissingSlots(List<SlotRec> target, IEnumerable<(SlotRec Slot, int Duration)> actual, Func<uint, int> duration) {
        var missing = new List<SlotRec>(target);
        foreach (var (slot, hours) in actual) {
            var index = missing.FindIndex(s => s.Slot == slot.Slot && s.CraftObjectId == slot.CraftObjectId);
            if (index < 0 || duration(slot.CraftObjectId) != hours)
                return null;
            missing.RemoveAt(index);
        }
        return missing;
    }

    private static (nint Agent, int Cycle) GetAgent() {
        var agent = AgentMJICraftSchedule.Instance();
        if (agent == null || agent->Data == null || WorkshopUtils.GetMaxWorkshops() != 4)
            throw new InvalidOperationException(Loc.Tr("Open the workshop agenda with all four workshops unlocked.", "请在解锁四座工坊后打开工坊排班界面。"));
        return ((nint)agent, agent->Data->CycleDisplayed);
    }

    private static bool SelectCycle(nint agent, int cycle) {
        if (ValidateAgent(agent)->CycleDisplayed == cycle)
            return false;
        ((AgentMJICraftSchedule*)agent)->SetDisplayedCycle(cycle);
        return true;
    }

    private static void RestoreCycle(nint address, int cycle) {
        var agent = AgentMJICraftSchedule.Instance();
        if (agent != null && (nint)agent == address && agent->Data != null) {
            agent->SetDisplayedCycle(cycle);
            agent->Data->Flags1 |= AgentMJICraftSchedule.DataFlags1.MaterialsUpdated;
        }
    }

    private static List<SlotRec>? GetMissingSlots(nint agent, int workshop, List<SlotRec> target, Func<uint, int> duration) {
        var actual = ValidateAgent(agent)->WorkshopSchedules[workshop];
        if (actual.NumScheduleEntries > actual.EntryData.Length)
            throw new InvalidOperationException(Loc.Tr("The game returned an invalid workshop schedule.", "游戏返回了无效的工坊排班。"));
        return MissingSlots(target, actual.EntryData[..actual.NumScheduleEntries].ToArray()
            .Select(e => (new SlotRec(e.StartingSlot, e.CraftObjectId), (int)e.Duration)), duration);
    }

    private static uint ReadRestDays(nint agent) => (ValidateAgent(agent)->RestCycles >> 7) & 0x7F;

    private static (int Cycle, int UpdateState, AgentMJICraftSchedule.DataFlags1 Flags1, AgentMJICraftSchedule.DataFlags2 Flags2) ReadCycleState(nint agent) {
        var data = ValidateAgent(agent);
        return (data->CycleDisplayed, data->UpdateState, data->Flags1, data->Flags2);
    }

    internal static bool IsCycleReadable(int updateState, AgentMJICraftSchedule.DataFlags1 flags1, AgentMJICraftSchedule.DataFlags2 flags2) {
        // The workshop can display cached schedules without a new response or the availability bit.
        return (flags2 & AgentMJICraftSchedule.DataFlags2.DisableInteraction) == 0 && HasScheduleData(updateState, flags1, flags2);
    }

    private static bool HasScheduleData(int updateState, AgentMJICraftSchedule.DataFlags1 flags1, AgentMJICraftSchedule.DataFlags2 flags2) {
        return updateState != ScheduleRequestPending
            && (updateState == ScheduleResponseReceived
                || (flags1 & AgentMJICraftSchedule.DataFlags1.DataInitialized) != 0
                || (flags2 & AgentMJICraftSchedule.DataFlags2.ScheduleDataAvailable) != 0);
    }

    private static AgentMJICraftSchedule.ScheduleData* ValidateAgent(nint address) {
        var agent = AgentMJICraftSchedule.Instance();
        if (agent == null || (nint)agent != address || agent->Data == null)
            throw new InvalidOperationException(Loc.Tr("The workshop agenda closed while checking the plan.", "检查排班时工坊界面已关闭。"));
        return agent->Data;
    }
}
