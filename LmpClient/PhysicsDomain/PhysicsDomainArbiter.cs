using LmpClient.Systems.Lock;
using LmpClient.Systems.SettingsSys;
using System;
using System.Collections.Generic;
using System.Linq;

namespace LmpClient.PhysicsDomain
{
    /// <summary>
    /// A "physics domain" is the set of vessels loaded in one client's physics range.
    /// When vessels owned by different players interact (a docking) the two domains overlap
    /// and exactly ONE client must publish the result to the network or the two authorities
    /// race each other (issue #380: exploding docking ports).
    ///
    /// The election is deterministic and computed locally: the lock store is replicated to
    /// every client so all of them reach the same verdict without any extra round trip
    /// </summary>
    public static class PhysicsDomainArbiter
    {
        /// <summary>
        /// Elects the player that must publish a couple between two vessels.
        /// Priority: control lock owner of the final (dominant) vessel, then control owner of the
        /// removed (weak) vessel, then the update lock owners in the same order. Returns null when
        /// nobody holds any lock, in which case the caller should publish (legacy behavior)
        /// </summary>
        public static string ElectCouplePublisher(Guid finalVesselId, Guid removedVesselId)
        {
            var candidate = LockSystem.LockQuery.GetControlLockOwner(finalVesselId);
            if (!string.IsNullOrEmpty(candidate)) return candidate;

            candidate = LockSystem.LockQuery.GetControlLockOwner(removedVesselId);
            if (!string.IsNullOrEmpty(candidate)) return candidate;

            candidate = LockSystem.LockQuery.GetUpdateLockOwner(finalVesselId);
            if (!string.IsNullOrEmpty(candidate)) return candidate;

            candidate = LockSystem.LockQuery.GetUpdateLockOwner(removedVesselId);
            if (!string.IsNullOrEmpty(candidate)) return candidate;

            return null;
        }

        /// <summary>
        /// True when this client is the elected publisher (or no election is possible)
        /// </summary>
        public static bool IAmCouplePublisher(Guid finalVesselId, Guid removedVesselId)
        {
            var publisher = ElectCouplePublisher(finalVesselId, removedVesselId);
            return publisher == null || publisher == SettingsSystem.CurrentSettings.PlayerName;
        }

        /// <summary>
        /// Telemetry: logs the domain overlap around a couple so elections can be audited from the logs
        /// </summary>
        public static void LogDomainSnapshot(Guid finalVesselId, Guid removedVesselId)
        {
            try
            {
                var owners = new HashSet<string>();
                var vessels = FlightGlobals.VesselsLoaded;
                if (vessels != null)
                {
                    for (var i = 0; i < vessels.Count; i++)
                    {
                        var owner = LockSystem.LockQuery.GetUpdateLockOwner(vessels[i].id);
                        if (!string.IsNullOrEmpty(owner)) owners.Add(owner);
                    }
                }

                var elected = ElectCouplePublisher(finalVesselId, removedVesselId) ?? "<none, legacy publish>";
                LunaLog.Log($"[LMP]: PhysicsDomain overlap. Players in domain: [{string.Join(", ", owners.ToArray())}]. " +
                            $"Couple {removedVesselId} -> {finalVesselId}. Elected publisher: {elected}. " +
                            $"I am {SettingsSystem.CurrentSettings.PlayerName}");
            }
            catch (Exception)
            {
                //Telemetry must never break a docking
            }
        }
    }
}
