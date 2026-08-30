using LmpClient.Base;
using LmpClient.Base.Interface;
using LmpClient.Network;
using LmpClient.Systems.TimeSync;
using LmpClient.Systems.Warp;
using LmpCommon.Message.Client;
using LmpCommon.Message.Data.Vessel;
using LmpCommon.Message.Interface;
using System;
using LmpCommon.Enums;

namespace LmpClient.Systems.VesselCoupleSys
{
    public class VesselCoupleMessageSender : SubSystem<VesselCoupleSystem>, IMessageSender
    {
        public void SendMessage(IMessageData msg)
        {
            NetworkSender.QueueOutgoingMessage(MessageFactory.CreateNew<VesselCliMsg>(msg));
        }

        public void SendVesselCouple(Vessel vessel, uint partFlightId, Guid coupledVesselId, uint coupledPartFlightId, CoupleTrigger trigger)
        {
            if (vessel == null) return;

            SendVesselCouple(vessel.id, partFlightId, coupledVesselId, coupledPartFlightId, trigger);
        }

        /// <summary>
        /// Overload that doesn't need the vessel reference. Used by the arbiter fallback where
        /// the weak vessel object may already be gone from the game by the time it fires
        /// </summary>
        public void SendVesselCouple(Guid vesselId, uint partFlightId, Guid coupledVesselId, uint coupledPartFlightId, CoupleTrigger trigger)
        {
            var msgData = NetworkMain.CliMsgFactory.CreateNewMessageData<VesselCoupleMsgData>();
            msgData.GameTime = TimeSyncSystem.UniversalTime;
            msgData.VesselId = vesselId;
            msgData.PartFlightId = partFlightId;
            msgData.CoupledVesselId = coupledVesselId;
            msgData.CoupledPartFlightId = coupledPartFlightId;
            msgData.SubspaceId = WarpSystem.Singleton.CurrentSubspace;
            msgData.Trigger = (int)trigger;

            SendMessage(msgData);
        }
    }
}
