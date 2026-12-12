using FFXIVClientStructs.FFXIV.Client.Game.MJI;
using Lumina.Data;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Linq;
using visland.Helpers;

namespace visland.Workshop;

internal unsafe class FavourReader(List<string> botNames) {
    public WorkshopSolver.FavourState ReadFavourState(bool nextWeek, bool includeScheduled = true) {
        var mji = MJIManager.Instance();
        if (mji == null || !mji->IsPlayerInSanctuary)
            throw new Exception(Loc.Tr("Favour data requires being on your island", "读取特供数据时必须位于自己的无人岛"));
        var favourites = mji->FavorState;
        if (favourites == null || favourites->UpdateState != 2)
            throw new InvalidOperationException(Loc.Tr("Favour data is not ready. Open the workshop or the felicitous furball's requests and try again.", "委托数据尚未就绪。请打开工坊或猫耳小员的委托界面后重试。"));
        var state = new WorkshopSolver.FavourState();
        var offset = nextWeek ? 6 : 3;
        for (var i = 0; i < 3; ++i) {
            state.CraftObjectIds[i] = favourites->CraftObjectIds[i + offset];
            state.CompletedCounts[i] = favourites->NumDelivered[i + offset] + (includeScheduled ? favourites->NumScheduled[i + offset] : 0);
        }
        if (!mji->DemandDirty)
            state.Popularity.Set(nextWeek ? mji->NextPopularity : mji->CurrentPopularity);
        if (state.CraftObjectIds.Any(id => id == 0))
            throw new Exception(Loc.Tr("Favour craft IDs not available yet", "特供工艺 ID 尚未就绪"));
        return state;
    }

    public bool IsReady() {
        var mji = MJIManager.Instance();
        return mji != null && mji->IsPlayerInSanctuary && mji->FavorState != null && mji->FavorState->UpdateState == 2;
    }

    public bool DemandAndFavoursReady() => IsReady() && !MJIManager.Instance()->DemandDirty;

    public void RequestFavoursIfNeeded() {
        var mji = MJIManager.Instance();
        if (mji == null || !mji->IsPlayerInSanctuary)
            throw new InvalidOperationException(Loc.Tr("Favour data requires being on your island", "读取特供数据时必须位于自己的无人岛"));
        if (!IsReady())
            mji->RequestFavorData();
    }

    public string CreateFavourRequestCommand(bool nextWeek) {
        var mji = MJIManager.Instance();
        var state = mji != null ? mji->FavorState : null;
        if (state == null || state->UpdateState != 2)
            throw new Exception(Loc.Format("Favour data not available: {0}", "特供数据尚不可用：{0}", state == null ? -1 : state->UpdateState));

        var res = "/favors";
        var offset = nextWeek ? 6 : 3;
        for (var i = 0; i < 3; ++i) {
            var id = state->CraftObjectIds[offset + i];
            var name = MJICraftworksObject.GetRow(id)?.WithLanguage(Language.English).Item.Value.Name ?? string.Empty;
            if (!name.IsEmpty)
                res += $" favor{i + 1}:{botNames[id].Replace("\'", "")}";
        }
        return res;
    }

    public void EnsureDemandFavoursAvailable(List<Func<bool>> pendingActions) {
        if (RequestDemandFavoursIfNeeded())
            pendingActions.Add(DemandAndFavoursReady);
    }

    public bool RequestDemandFavoursIfNeeded() {
        var mji = MJIManager.Instance();
        if (mji == null || !mji->IsPlayerInSanctuary)
            throw new InvalidOperationException(Loc.Tr("Favour data requires being on your island", "读取特供数据时必须位于自己的无人岛"));
        if (DemandAndFavoursReady())
            return false;
        WorkshopUtils.RequestDemandFavours();
        return true;
    }

    public List<WorkshopSolver.WorkshopRec> SolveRecOverrides(bool nextWeek)
        => new WorkshopSolverFavourSheet(ReadFavourState(nextWeek)).Recs;
}
