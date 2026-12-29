namespace OpenCim.Gem.EquipmentSim;

public sealed record SimStateChange(string Model, string From, string To, string? EventKey = null);

/// <summary>
/// E30 Communications / CONTROL 状态机（V1）。只包含状态与迁移；消息收发、事件上报、SV 更新由设备运行时负责。
/// </summary>
public sealed class GemStateMachine
{
    private readonly SimCommMode _commMode;
    private readonly SimInitialControlState _attemptFailure;

    public GemStateMachine(StateMachineConfig config)
    {
        _commMode = config.CommMode;
        _attemptFailure = config.AttemptOnlineFailure;
        Communications = config.CommMode == SimCommMode.HostInitiated
            ? CommunicationsState.WaitCrFromHost
            : CommunicationsState.WaitCra;
        OnlineSubstate = config.InitialControl switch
        {
            SimInitialControlState.OnlineRemote => SimOnlineSubstate.Remote,
            SimInitialControlState.OnlineLocal => SimOnlineSubstate.Local,
            _ => config.OnlineSubstate,
        };
        Control = config.InitialControl switch
        {
            SimInitialControlState.EquipmentOffline => ControlState.EquipmentOffline,
            SimInitialControlState.HostOffline => ControlState.HostOffline,
            SimInitialControlState.OnlineLocal => ControlState.OnlineLocal,
            SimInitialControlState.OnlineRemote => ControlState.OnlineRemote,
            _ => ControlState.EquipmentOffline,
        };
    }

    public CommunicationsState Communications { get; private set; }

    public ControlState Control { get; private set; }

    public SimOnlineSubstate OnlineSubstate { get; private set; }

    public string ProcessingDisplay => "IDLE";

    public bool IsCommunicating => Communications == CommunicationsState.Communicating;

    public bool IsOnline => Control is ControlState.OnlineLocal or ControlState.OnlineRemote;

    public List<SimStateChange> OnSessionSelected()
    {
        var changes = new List<SimStateChange>();
        if (Communications == CommunicationsState.NotCommunicating)
        {
            var next = _commMode == SimCommMode.HostInitiated
                ? CommunicationsState.WaitCrFromHost
                : CommunicationsState.WaitCra;
            ChangeCommunications(next, changes);
        }

        return changes;
    }

    public List<SimStateChange> OnSessionDisconnected()
    {
        var changes = new List<SimStateChange>();
        if (Communications is not (CommunicationsState.Disabled or CommunicationsState.Enabled or CommunicationsState.NotCommunicating))
        {
            ChangeCommunications(CommunicationsState.NotCommunicating, changes);
        }

        if (Control == ControlState.AttemptOnline)
        {
            ChangeControl(ToControlState(_attemptFailure), null, changes);
        }

        return changes;
    }

    public List<SimStateChange> OnHostEstablishCommunications()
    {
        var changes = new List<SimStateChange>();
        ChangeCommunications(CommunicationsState.Communicating, changes);
        return changes;
    }

    public List<SimStateChange> OnEstablishCommunicationsAck(bool accepted)
    {
        var changes = new List<SimStateChange>();
        if (!accepted)
        {
            if (Communications == CommunicationsState.WaitCra)
            {
                ChangeCommunications(CommunicationsState.WaitDelay, changes);
            }

            return changes;
        }

        if (Communications is CommunicationsState.WaitCra or CommunicationsState.WaitDelay)
        {
            ChangeCommunications(CommunicationsState.Communicating, changes);
        }

        return changes;
    }

    /// <summary>WAIT DELAY 下收到非 S1F13：丢弃不回，并把状态拉回 WAIT CRA 以便重发 S1F13。</summary>
    public bool TryRecoverFromWaitDelay(byte stream, byte function, List<SimStateChange> changes)
    {
        if (Communications != CommunicationsState.WaitDelay || (stream == 1 && function == 13))
        {
            return false;
        }

        ChangeCommunications(CommunicationsState.WaitCra, changes);
        return true;
    }

    public bool ShouldDropInbound(byte stream, byte function)
    {
        if (Communications == CommunicationsState.Communicating)
        {
            return false;
        }

        return !((stream == 1 && function == 13) || (stream == 1 && function == 14));
    }

    public List<SimStateChange> OnOperatorOnline(out bool accepted)
    {
        var changes = new List<SimStateChange>();
        accepted = Control == ControlState.EquipmentOffline;
        if (accepted)
        {
            ChangeControl(ControlState.AttemptOnline, null, changes);
        }

        return changes;
    }

    public List<SimStateChange> OnOperatorOffline()
    {
        var changes = new List<SimStateChange>();
        if (Control == ControlState.EquipmentOffline)
        {
            return changes;
        }

        ChangeControl(ControlState.EquipmentOffline, "equipmentOffline", changes);
        return changes;
    }

    public List<SimStateChange> OnOperatorSetOnlineSubstate(SimOnlineSubstate substate, out bool accepted)
    {
        var changes = new List<SimStateChange>();
        accepted = IsOnline;
        if (!accepted)
        {
            return changes;
        }

        var next = substate == SimOnlineSubstate.Local ? ControlState.OnlineLocal : ControlState.OnlineRemote;
        if (Control == next && OnlineSubstate == substate)
        {
            return changes;
        }

        OnlineSubstate = substate;
        var eventKey = substate == SimOnlineSubstate.Local ? "controlStateLocal" : "controlStateRemote";
        ChangeControl(next, eventKey, changes);
        return changes;
    }

    /// <summary>主机 S1F15 请求下线；返回 OFLACK（0=确认）。</summary>
    public byte OnHostRequestOffline(List<SimStateChange> changes)
    {
        if (Control is ControlState.OnlineLocal or ControlState.OnlineRemote)
        {
            ChangeControl(ControlState.HostOffline, "equipmentOffline", changes);
        }

        return 0;
    }

    /// <summary>主机 S1F17 请求上线；返回 ONLACK（0=接受，1=不允许，2=已在线）。</summary>
    public byte OnHostRequestOnline(List<SimStateChange> changes)
    {
        if (Control == ControlState.HostOffline)
        {
            var next = OnlineSubstate == SimOnlineSubstate.Remote ? ControlState.OnlineRemote : ControlState.OnlineLocal;
            var eventKey = OnlineSubstate == SimOnlineSubstate.Remote ? "controlStateRemote" : "controlStateLocal";
            ChangeControl(next, eventKey, changes);
            return 0;
        }

        if (IsOnline)
        {
            return 2;
        }

        return 1;
    }

    public List<SimStateChange> OnS1F2Received()
    {
        var changes = new List<SimStateChange>();
        if (Control != ControlState.AttemptOnline)
        {
            return changes;
        }

        var next = OnlineSubstate == SimOnlineSubstate.Remote ? ControlState.OnlineRemote : ControlState.OnlineLocal;
        var eventKey = OnlineSubstate == SimOnlineSubstate.Remote ? "controlStateRemote" : "controlStateLocal";
        ChangeControl(next, eventKey, changes);
        return changes;
    }

    public List<SimStateChange> OnS1F0Received()
    {
        var changes = new List<SimStateChange>();
        if (Control == ControlState.AttemptOnline)
        {
            ChangeControl(ToControlState(_attemptFailure), null, changes);
        }

        return changes;
    }

    public List<SimStateChange> OnAttemptOnlineTimeout()
    {
        var changes = new List<SimStateChange>();
        if (Control == ControlState.AttemptOnline)
        {
            ChangeControl(ToControlState(_attemptFailure), null, changes);
        }

        return changes;
    }

    private void ChangeCommunications(CommunicationsState next, List<SimStateChange> changes)
    {
        if (Communications == next)
        {
            return;
        }

        var from = Communications;
        Communications = next;
        changes.Add(new SimStateChange("communications", from.ToDisplay(), next.ToDisplay()));
    }

    private void ChangeControl(ControlState next, string? eventKey, List<SimStateChange> changes)
    {
        if (Control == next)
        {
            return;
        }

        var from = Control;
        Control = next;
        changes.Add(new SimStateChange("control", from.ToDisplay(), next.ToDisplay(), eventKey));
    }

    private static ControlState ToControlState(SimInitialControlState state) => state switch
    {
        SimInitialControlState.EquipmentOffline => ControlState.EquipmentOffline,
        SimInitialControlState.HostOffline => ControlState.HostOffline,
        SimInitialControlState.OnlineLocal => ControlState.OnlineLocal,
        SimInitialControlState.OnlineRemote => ControlState.OnlineRemote,
        _ => ControlState.EquipmentOffline,
    };
}
