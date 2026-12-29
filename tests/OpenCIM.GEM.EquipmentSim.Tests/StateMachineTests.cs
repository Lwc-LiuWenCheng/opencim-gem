using OpenCim.Gem.EquipmentSim;

namespace OpenCIM.GEM.EquipmentSim.Tests;

public sealed class StateMachineTests
{
    [Fact]
    public void HostInitiatedStateMachineFollowsE30ControlRules()
    {
        var config = new StateMachineConfig(
            SimCommMode.HostInitiated,
            SimInitialControlState.EquipmentOffline,
            SimOnlineSubstate.Local,
            SimInitialControlState.HostOffline);
        var machine = new GemStateMachine(config);
        Assert.Equal(CommunicationsState.WaitCrFromHost, machine.Communications);
        Assert.Equal(ControlState.EquipmentOffline, machine.Control);
        Assert.True(machine.ShouldDropInbound(1, 1));
        Assert.False(machine.ShouldDropInbound(1, 13));

        var changes = machine.OnHostEstablishCommunications();
        Assert.Equal(CommunicationsState.Communicating, machine.Communications);
        Assert.Equal("communications", changes.Single().Model);
        Assert.Equal("WAIT CR FROM HOST", changes.Single().From);
        Assert.Equal("COMMUNICATING", changes.Single().To);

        changes = machine.OnOperatorOnline(out var accepted);
        Assert.True(accepted);
        Assert.Equal(ControlState.AttemptOnline, machine.Control);
        Assert.Equal("EQUIPMENT OFF-LINE", changes.Single().From);
        Assert.Equal("ATTEMPT ON-LINE", changes.Single().To);

        Assert.False(machine.OnOperatorOnline(out accepted).Count > 0);
        Assert.False(accepted);

        changes = machine.OnS1F2Received();
        Assert.Equal(ControlState.OnlineLocal, machine.Control);
        Assert.Equal("controlStateLocal", changes.Single().EventKey);

        changes = machine.OnOperatorSetOnlineSubstate(SimOnlineSubstate.Remote, out accepted);
        Assert.True(accepted);
        Assert.Equal(ControlState.OnlineRemote, machine.Control);
        Assert.Equal("controlStateRemote", changes.Single().EventKey);
        Assert.Empty(machine.OnOperatorSetOnlineSubstate(SimOnlineSubstate.Remote, out accepted));
        Assert.True(accepted);

        changes = [];
        Assert.Equal(2, machine.OnHostRequestOnline(changes));
        Assert.Empty(changes);

        changes = [];
        Assert.Equal(0, machine.OnHostRequestOffline(changes));
        Assert.Equal(ControlState.HostOffline, machine.Control);
        Assert.Equal("equipmentOffline", changes.Single().EventKey);

        changes = [];
        Assert.Equal(0, machine.OnHostRequestOnline(changes));
        Assert.Equal(ControlState.OnlineRemote, machine.Control);
        Assert.Equal("controlStateRemote", changes.Single().EventKey);

        changes = [];
        Assert.Equal(2, machine.OnHostRequestOnline(changes));
        Assert.Empty(changes);

        changes = machine.OnOperatorOffline();
        Assert.Equal(ControlState.EquipmentOffline, machine.Control);
        Assert.Equal("equipmentOffline", changes.Single().EventKey);
        Assert.Empty(machine.OnOperatorOffline());

        Assert.Empty(machine.OnOperatorSetOnlineSubstate(SimOnlineSubstate.Local, out accepted));
        Assert.False(accepted);

        Assert.Equal(1, machine.OnHostRequestOnline(new List<SimStateChange>()));
    }

    [Fact]
    public void EquipmentInitiatedCommPathHandlesRejectAndWaitDelayRecovery()
    {
        var machine = new GemStateMachine(new StateMachineConfig(
            SimCommMode.EquipmentInitiated,
            SimInitialControlState.OnlineRemote,
            SimOnlineSubstate.Remote,
            SimInitialControlState.EquipmentOffline));
        Assert.Equal(CommunicationsState.WaitCra, machine.Communications);
        Assert.Equal(ControlState.OnlineRemote, machine.Control);
        Assert.True(machine.ShouldDropInbound(1, 1));
        Assert.False(machine.ShouldDropInbound(1, 14));

        var changes = machine.OnEstablishCommunicationsAck(accepted: false);
        Assert.Equal(CommunicationsState.WaitDelay, machine.Communications);
        Assert.Equal("WAIT DELAY", changes.Single().To);

        changes = [];
        Assert.True(machine.TryRecoverFromWaitDelay(1, 1, changes));
        Assert.Equal(CommunicationsState.WaitCra, machine.Communications);
        Assert.Equal("WAIT CRA", changes.Single().To);
        Assert.False(machine.TryRecoverFromWaitDelay(1, 13, new List<SimStateChange>()));

        changes = machine.OnEstablishCommunicationsAck(accepted: true);
        Assert.Equal(CommunicationsState.Communicating, machine.Communications);
        Assert.Equal("COMMUNICATING", changes.Single().To);

        changes = machine.OnSessionDisconnected();
        Assert.Equal(CommunicationsState.NotCommunicating, machine.Communications);
        Assert.Equal("NOT COMMUNICATING", changes.Single().To);
        changes = machine.OnSessionSelected();
        Assert.Equal(CommunicationsState.WaitCra, machine.Communications);
        Assert.Equal("WAIT CRA", changes.Single().To);
    }

    [Fact]
    public void AttemptOnlineFailureAndDisconnectUseConfiguredFailureState()
    {
        var machine = new GemStateMachine(new StateMachineConfig(
            SimCommMode.HostInitiated,
            SimInitialControlState.EquipmentOffline,
            SimOnlineSubstate.Local,
            SimInitialControlState.EquipmentOffline));
        machine.OnHostEstablishCommunications();
        machine.OnOperatorOnline(out _);
        var changes = machine.OnS1F0Received();
        Assert.Equal(ControlState.EquipmentOffline, machine.Control);
        Assert.Equal("ATTEMPT ON-LINE", changes.Single().From);

        machine.OnOperatorOnline(out _);
        Assert.Equal(ControlState.AttemptOnline, machine.Control);
        changes = machine.OnSessionDisconnected();
        Assert.Equal(ControlState.EquipmentOffline, machine.Control);
        Assert.Equal(CommunicationsState.NotCommunicating, machine.Communications);
        Assert.Equal(2, changes.Count);

        var timeoutMachine = new GemStateMachine(new StateMachineConfig(
            SimCommMode.HostInitiated,
            SimInitialControlState.EquipmentOffline,
            SimOnlineSubstate.Local,
            SimInitialControlState.HostOffline));
        timeoutMachine.OnHostEstablishCommunications();
        timeoutMachine.OnOperatorOnline(out _);
        timeoutMachine.OnAttemptOnlineTimeout();
        Assert.Equal(ControlState.HostOffline, timeoutMachine.Control);
    }
}
