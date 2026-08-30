using LmpClient.Base;
using LmpClient.PhysicsDomain;
using LmpClient.Systems.Lock;
using LmpClient.Systems.SettingsSys;
using LmpClient.Systems.VesselRemoveSys;
using LmpClient.Systems.Warp;
using LmpClient.Utilities;
using LmpClient.VesselUtilities;
using System;
using LmpCommon.Enums;

namespace LmpClient.Systems.VesselCoupleSys
{
    public class VesselCoupleEvents : SubSystem<VesselCoupleSystem>
    {
        public void CoupleStart(Part partFrom, Part partTo)
        {
            if (VesselCommon.IsSpectating || System.IgnoreEvents) return;

            //If neither the vessel 1 or vessel2 locks belong to us, ignore the coupling
            if (!LockSystem.LockQuery.UpdateLockBelongsToPlayer(partFrom.vessel.id, SettingsSystem.CurrentSettings.PlayerName) &&
                !LockSystem.LockQuery.UpdateLockBelongsToPlayer(partTo.vessel.id, SettingsSystem.CurrentSettings.PlayerName)) return;

            LunaLog.Log($"Detected part couple! Part: {partFrom.partName} Vessel: {partFrom.vessel.id} - CoupledPart: {partTo.partName} CoupledVessel: {partTo.vessel.id}");
        }

        public void CoupleComplete(Part partFrom, Part partTo, Guid removedVesselId)
        {
            if (VesselCommon.IsSpectating || System.IgnoreEvents) return;

            //If neither the vessel 1 or vessel2 locks belong to us, ignore the coupling
            if (!LockSystem.LockQuery.UpdateLockBelongsToPlayer(partFrom.vessel.id, SettingsSystem.CurrentSettings.PlayerName) &&
                !LockSystem.LockQuery.UpdateLockBelongsToPlayer(removedVesselId, SettingsSystem.CurrentSettings.PlayerName)) return;

            LunaLog.Log($"Couple complete! Removed vessel: {removedVesselId}");

            //Yes, the couple event is called by the WEAK vessel!!
            var trigger = partTo.FindModuleImplementing<ModuleDockingNode>() != null ? CoupleTrigger.DockingNode :
                partTo.FindModuleImplementing<ModuleGrappleNode>() != null ? CoupleTrigger.GrappleNode :
                partTo.FindModuleImplementing<KerbalEVA>() != null ? CoupleTrigger.Kerbal : CoupleTrigger.Other;

            var finalVesselId = partFrom.vessel.id;
            PhysicsDomainArbiter.LogDomainSnapshot(finalVesselId, removedVesselId);

            //When two players are involved in a docking, KSP fires the couple on BOTH clients and
            //both used to publish it, racing each other (exploding ports, issue #380). The physics
            //domain arbiter elects exactly one publisher from the replicated lock state. The other
            //client stays silent but keeps a delayed fallback in case the publisher goes silent
            if (PhysicsDomainArbiter.IAmCouplePublisher(finalVesselId, removedVesselId))
            {
                System.MessageSender.SendVesselCouple(partFrom.vessel, partTo.flightID, removedVesselId, partFrom.flightID, trigger);
                VesselRemoveSystem.Singleton.MessageSender.SendVesselRemove(removedVesselId, false, $"Coupled/Docked ({trigger})");
            }
            else
            {
                var partToFlightId = partTo.flightID;
                var partFromFlightId = partFrom.flightID;

                LunaLog.Log($"[LMP]: Couple publish suppressed. Elected publisher: {PhysicsDomainArbiter.ElectCouplePublisher(finalVesselId, removedVesselId)}");
                CoroutineUtil.StartDelayedRoutine($"CouplePublishFallback-{removedVesselId}", () =>
                {
                    if (VesselCoupleSystem.Singleton.CoupleObserved(removedVesselId)) return;

                    LunaLog.LogWarning($"[LMP]: Elected couple publisher went silent. Publishing couple {removedVesselId} -> {finalVesselId} as fallback");
                    VesselCoupleSystem.Singleton.MessageSender.SendVesselCouple(finalVesselId, partToFlightId, removedVesselId, partFromFlightId, trigger);
                    VesselRemoveSystem.Singleton.MessageSender.SendVesselRemove(removedVesselId, false, $"Coupled/Docked fallback ({trigger})");
                }, 5f);
            }

            var ownFinalVessel = LockSystem.LockQuery.UpdateLockBelongsToPlayer(partFrom.vessel.id, SettingsSystem.CurrentSettings.PlayerName);
            if (ownFinalVessel)
            {
                foreach (var kerbal in partFrom.vessel.GetVesselCrew())
                {
                    LockSystem.Singleton.AcquireKerbalLock(kerbal.name, true);
                }

                JumpIfVesselOwnerIsInFuture(removedVesselId);
            }
            else
            {
                JumpIfVesselOwnerIsInFuture(partFrom.vessel.id);
            }

            VesselRemoveSystem.Singleton.DelayedKillVessel(removedVesselId, false, "Killing coupled vessel during a detected coupling", 500);
            LockSystem.Singleton.ReleaseAllVesselLocks(null, removedVesselId);
        }


        /// <summary>
        /// Jumps to the subspace of the controller vessel in case they're more advanced in time
        /// </summary>
        private static void JumpIfVesselOwnerIsInFuture(Guid vesselId)
        {
            var dominantVesselOwner = LockSystem.LockQuery.GetControlLockOwner(vesselId);
            if (dominantVesselOwner != null)
            {
                var dominantVesselOwnerSubspace = WarpSystem.Singleton.GetPlayerSubspace(dominantVesselOwner);
                WarpSystem.Singleton.WarpIfSubspaceIsMoreAdvanced(dominantVesselOwnerSubspace);
            }
        }
    }
}
