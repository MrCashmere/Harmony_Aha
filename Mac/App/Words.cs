namespace CommShare.Mac.App;

internal static class Words
{
    internal static string Step(Phase p) => p switch
    {
        Phase.Loading => "正在读取本机设置",
        Phase.Ready => "准备就绪",
        Phase.Searching => "正在搜索附近的手机",
        Phase.ListingPaired => "正在读取系统已配对设备",
        Phase.OpeningRadio => "正在打开蓝牙通道",
        Phase.WaitingForInquiry => "正在结束蓝牙搜索",
        Phase.LinkingRadio => "正在连接手机蓝牙",
        Phase.QueryingService => "正在查找通信共享服务",
        Phase.TargetingService => "正在单独查询通信共享服务",
        Phase.OpeningRfcomm => "正在打开蓝牙数据通道",
        Phase.RadioReady => "蓝牙数据通道已打开",
        Phase.ConfirmPhone => "请在手机上确认配对",
        Phase.EnterPin => "输入手机上的配对码",
        Phase.PairProof => "正在验证配对码",
        Phase.VerifyPairing => "正在重新连接并确认身份",
        Phase.Preflight => "正在检查无线网络",
        Phase.AuthorizeAhead => "请在 Mac 上确认授权",
        Phase.Authenticate => "正在验证已配对手机",
        Phase.QueryGroup => "正在检查手机的直连状态",
        Phase.AskGroup => "正在等待手机创建网络",
        Phase.Joining => "正在加入手机网络",
        Phase.Addressing => "正在确认本机地址",
        Phase.WaitingAddress => "正在等待手机分配地址",
        Phase.AuthorizeAddress => "正在等待 Mac 管理员授权",
        Phase.ApplyAddress => "正在添加临时地址",
        Phase.ConfirmAddress => "正在检查到手机的直连路由",
        Phase.LinkAuthentication => "正在验证无线连接",
        Phase.OpenChannel => "正在打开共享通道",
        Phase.RequestMobile => "正在请求移动数据",
        Phase.AuthorizeRoute => "正在等待手机授权",
        Phase.ConfigureRoute => "正在检查网关和 DNS",
        Phase.VerifyInternet => "正在验证上网连接",
        Phase.Online => "正在使用手机网络",
        Phase.LinkOnly => "已连接，上网尚未验证",
        Phase.Restoring => "正在恢复原网络",
        Phase.Stopped => "已停止",
        Phase.Failed => "操作未完成",
        _ => "通信共享"
    };
    internal static string AuthStepName(AuthStep step) => step switch
    {
        AuthStep.Identity => "核对设备身份",
        AuthStep.Capabilities => "确认认证方式",
        AuthStep.Challenge => "等待手机回应",
        AuthStep.Proof => "核验双方证明",
        AuthStep.NodeInfo => "核验设备信息",
        AuthStep.CloseAck => "等待手机确认",
        AuthStep.Verified => "身份验证完成",
        _ => "身份验证"
    };
    internal static string AuthTitle(AuthDetails details) =>
        (details.Link == AuthLink.Bluetooth ? "蓝牙" : "Wi‑Fi") + "  ·  " + AuthStepName(details.Step);
    internal static string AuthVersion(AuthDetails? auth) =>
        auth?.PeerVersion is int number ? "  ·  认证版本 " + number : "";
    private static string Target(RouteTarget target) => target switch
    {
        RouteTarget.Default => "默认路由",
        RouteTarget.Phone => "到手机的路由",
        RouteTarget.Dns => "DNS 路由",
        RouteTarget.Website => "网页路由",
        _ => "上网出口"
    };
    internal static string RouteLabel(RouteDetails details)
    {
        var reason = details.State switch
        {
            RouteState.Missing => "暂未建立",
            RouteState.Direct => "直连",
            RouteState.ViaPhone => "经手机",
            RouteState.Tunnel => "隧道接口",
            RouteState.OtherInterface => "其他网卡",
            RouteState.OtherGateway => "其他网关",
            RouteState.OtherSource => "源地址变化",
            RouteState.HostUnreachable => "手机不可达",
            RouteState.NetworkUnreachable => "网络不可达",
            RouteState.Blocked => "系统阻止",
            RouteState.Denied => "读取被拒",
            RouteState.Timeout => "读取超时",
            RouteState.NoInterface => "缺少接口信息",
            _ => "无法读取"
        };
        return $"{Target(details.Target)}  ·  {reason}";
    }
    internal static bool SuggestBluetooth(ProgressInfo state) =>
        state is { Fault: Fault.SignalTimeout, Channel: { Step: ChannelStep.Signal, Initial: ChannelPath.Wifi,
            InitialClosed: true, InitialAccepted: false, InitialDataReceived: false, Incoming: IncomingOpen.None,
            GroupRequest: ChannelPath.None, GroupMismatch: false, Owner: not (OwnerCheck.Changed or OwnerCheck.Confirmed),
            EarlyCallback: ListenerWait.None,
            Firewall: not (InboundPolicy.BlockAll or InboundPolicy.AppBlocked),
            Endpoint: ChannelPath.None, Reuse: ChannelPath.None, Signal: ChannelPath.None, Refusal: null } };

    internal static string ChannelTitle(ChannelDetails details) => details.Step switch
    {
        ChannelStep.Endpoint when details.Owner is OwnerCheck.Waiting or OwnerCheck.Changed => "正在核对手机直连接口",
        ChannelStep.Endpoint => "正在交换共享端口",
        ChannelStep.Connect when details.Initial == ChannelPath.Bluetooth => "正在发送蓝牙共享请求",
        ChannelStep.InitialReply when details.Initial == ChannelPath.Bluetooth => "正在等待蓝牙回应",
        ChannelStep.Connect => "正在连接手机共享服务",
        ChannelStep.InitialReply => "正在确认初始通道",
        ChannelStep.Signal => "正在等待手机回连",
        ChannelStep.Capability => "正在确认手机共享能力",
        ChannelStep.Modem => "正在初始化移动网络",
        ChannelStep.Availability => "正在确认移动数据状态",
        ChannelStep.Activation => "正在等待手机开通共享",
        ChannelStep.User => "正在等待数据通道",
        ChannelStep.Configuration => "正在接收移动网络配置",
        _ => "正在等待手机确认路由"
    };

    internal static string ChannelHint(ChannelDetails details) => details.Step switch
    {
        ChannelStep.Endpoint when details.Owner == OwnerCheck.Waiting =>
            "已连入临时 Wi‑Fi，正在核对手机的直连地址。请保持当前连接。",
        ChannelStep.Connect or ChannelStep.InitialReply when details.Initial == ChannelPath.Bluetooth =>
            "本次通过蓝牙发起共享。请保持手机解锁，保留当前的临时 Wi‑Fi 连接。",
        ChannelStep.Signal when details.Incoming == IncomingOpen.Tcp =>
            "已收到手机连接，正在核对通道信息。请保持手机解锁。",
        ChannelStep.Signal when details.Incoming is IncomingOpen.UnsupportedBluetooth or IncomingOpen.UnsupportedTcp =>
            "收到的回连未通过检查，正在等待手机再次请求连接。",
        ChannelStep.Signal when details.GroupRequest != ChannelPath.None =>
            "已回应手机的直连请求，正在等待共享确认。请保持手机解锁。",
        ChannelStep.Signal when details.InitialClosed && !details.InitialAccepted =>
            "初始通道已关闭，手机仍可回连。请保持手机解锁，查看是否有共享提示。",
        ChannelStep.Signal => "请保持手机解锁，查看是否有共享提示。若 Mac 询问，请允许 CommShare 接收入站连接。",
        ChannelStep.User => "手机已同意开通共享。请保持 Wi‑Fi 和蓝牙连接。",
        ChannelStep.Availability when details.MobileReady == false =>
            "手机报告移动数据暂不可用。请检查手机的数据开关、信号和通信共享。",
        _ => "请保持手机解锁、通信共享开启，暂时不要切换 Wi‑Fi。"
    };

    internal static string ChannelLabel(ChannelDetails details)
    {
        var path = details.Signal switch
        {
            ChannelPath.Bluetooth => "蓝牙信令",
            ChannelPath.Wifi when details.ReusedEndpoint => "Wi‑Fi 信令 · 端口复用",
            ChannelPath.Wifi => "Wi‑Fi 信令",
            _ when details.Incoming == IncomingOpen.Tcp => "已收到连接",
            _ when details.Owner == OwnerCheck.Changed => "直连接口不符",
            _ when details.Firewall == InboundPolicy.BlockAll => "系统限制入站",
            _ when details.Firewall == InboundPolicy.AppBlocked => "应用被限制入站",
            _ when details.Reuse is ChannelPath.Bluetooth or ChannelPath.Both => "蓝牙复用",
            _ when details.Reuse == ChannelPath.Wifi => "Wi‑Fi 复用",
            _ when details.Endpoint != ChannelPath.None => "收到回连端口请求",
            _ when details.GroupRequest != ChannelPath.None => "已回应直连请求",
            _ when details.GroupMismatch => "直连请求不匹配",
            _ when details.EarlyCallback == ListenerWait.Expired => "回连请求早于监听就绪",
            _ when details.InitialClosed && details.InitialAccepted => "初始确认后关闭",
            _ when details.InitialClosed && details.InitialDataReceived => "收到数据后关闭",
            _ when details.SilentClose && details.InitialLifetimeMs is long ms => $"初始通道 {ms} 毫秒后关闭",
            _ when details.InitialClosed => "初始通道关闭，未收到数据",
            _ when details.Owner == OwnerCheck.Confirmed => "直连接口已确认",
            _ when details.Owner == OwnerCheck.NoAddress => "未返回直连地址",
            _ when details.Owner == OwnerCheck.NoReply => "直连查询未回应",
            _ => ""
        };
        var source = details.Refusal switch
        {
            RefusalSource.DirectOpen => "服务连接被拒绝",
            RefusalSource.BluetoothOpen => "蓝牙请求被拒绝",
            RefusalSource.Initial => "初始请求被拒绝",
            RefusalSource.Activation => "移动数据请求被拒绝",
            RefusalSource.Route => "路由请求被拒绝",
            _ => ""
        };
        string start = details.Initial == ChannelPath.Bluetooth ? "蓝牙发起" : "";
        return string.Join("  ·  ", new[] { $"{details.ElapsedMs / 1000.0:0.0} 秒", start, path, source }.Where(x => x.Length != 0));
    }

    internal static string Failure(ProgressInfo state)
    {
        if (state.Channel is ChannelDetails channel)
        {
            if (state.Fault == Fault.MobileDeclined && channel.Refusal == RefusalSource.BluetoothOpen)
                return "手机未接受蓝牙共享请求。已停止本次连接，原有配对已保留。";
            if (state.Fault == Fault.ChannelOpenTimeout && channel is
                { Initial: ChannelPath.Bluetooth, Step: ChannelStep.InitialReply })
                return "手机未在规定时间内回应蓝牙共享请求。请保留配对并导出诊断。";
            if (state.Fault == Fault.DataChannel && channel is
                { Initial: ChannelPath.Bluetooth, Step: ChannelStep.Connect or ChannelStep.InitialReply })
                return "未能建立并验证蓝牙共享通道。请保留配对，等连接停止后导出诊断。";
            // These codes belong to the initial mobile handshake. Activation
            // and TCP-direct errors have their own numeric namespaces.
            if (state.Fault == Fault.MobileDeclined && (channel.Refusal == RefusalSource.Initial ||
                channel.Refusal == null && channel.Step == ChannelStep.Signal))
                return state.PeerCode switch
                {
                    1 => "手机未授权共享移动数据。请在手机上确认通信共享授权。",
                    2 => "手机要求先关闭个人热点。关闭后保持移动数据和通信共享开启，再重新连接。",
                    3 => "其他设备正在使用手机热点。请先断开这些设备，再重新连接。",
                    _ => Error(state.Fault, state.PeerCode)
                };
            if (state.Fault == Fault.DataChannel && channel.Signal != ChannelPath.None)
                return "手机已回连，共享协商期间通道中断。请保持手机解锁，若仍失败请导出诊断。";
            if (state.Fault == Fault.DataChannel && channel.Step == ChannelStep.Signal)
                return "等待回连时共享通道异常中断。请保留配对，若重复出现请导出诊断。";
            if (state.Fault == Fault.SignalTimeout && channel.Incoming == IncomingOpen.Tcp)
                return "Mac 已收到手机的连接，但未完成信令通道确认。请保留配对并导出诊断。";
            if (state.Fault == Fault.SignalTimeout && channel.Firewall == InboundPolicy.BlockAll)
                return "未收到回连。系统防火墙已开启“阻止所有传入连接”。请在“网络 → 防火墙 → 选项”中核对。";
            if (state.Fault == Fault.SignalTimeout && channel.Firewall == InboundPolicy.AppBlocked)
                return "未收到回连。请在“网络 → 防火墙 → 选项”中允许 CommShare 接收入站连接。";
            if (state.Fault == Fault.SignalTimeout && (channel.Endpoint != ChannelPath.None || channel.Reuse != ChannelPath.None))
                return "手机已联系 Mac 协商回连，但信令通道未建立。请核对本地网络和入站连接权限。";
            if (state.Fault == Fault.SignalTimeout && channel.GroupRequest != ChannelPath.None)
                return "已回应手机的直连请求，仍未收到共享回连。请保留配对并导出诊断。";
            if (state.Fault == Fault.SignalTimeout && channel.GroupMismatch)
                return "手机发来的直连请求与当前网络不符，未收到共享回连。请重新连接并保持临时 Wi‑Fi 不变。";
            if (state.Fault == Fault.SignalTimeout && channel.InitialAccepted)
                return "手机已确认初始请求，Mac 未收到后续连接。请核对本地网络和入站连接权限。";
            if (state.Fault == Fault.SignalTimeout && channel.InitialDataReceived)
                return "收到手机数据，但未识别到共享确认，也未等到回连。请保留配对并导出诊断。";
            if (state.Fault == Fault.SignalTimeout && channel.EarlyCallback == ListenerWait.Expired)
                return "手机请求回连时，Mac 还未完成直连验证。等待监听端口就绪超时，原有配对已保留。";
            if (state.Fault == Fault.SignalTimeout && channel is { Owner: OwnerCheck.Confirmed, SilentClose: true })
            {
                string path = channel.Initial == ChannelPath.Bluetooth ? "蓝牙" : "Wi‑Fi";
                return $"手机已确认直连地址。{path} 初始通道关闭后，未收到共享确认或回连。原有配对已保留。";
            }
            if (SuggestBluetooth(state))
                return "初始通道已关闭，未收到手机确认或回连。可改用蓝牙发起共享，无需重新配对。";
            if (state.Fault == Fault.SignalTimeout && channel.Initial == ChannelPath.Bluetooth)
                return "蓝牙通道已建立，未收到手机的共享确认或回连。请保留配对并导出诊断。";
            if (state.Fault == Fault.MobileTimeout && channel.Step == ChannelStep.Activation)
                return "手机尚未确认开通共享。请查看手机上的授权提示，若仍失败请导出诊断。";
            if (state.Fault == Fault.MobileTimeout && channel.Step == ChannelStep.Configuration)
                return "数据通道已打开，仍未收到网络配置。请确认手机能使用移动数据上网后重试。";
            if (state.Fault == Fault.MobileTimeout && channel.Step is ChannelStep.Modem or ChannelStep.Capability)
                return "手机已回连，移动网络初始化未完成。请确认通信共享保持开启，若仍失败请导出诊断。";
        }
        if (state.Route is not RouteDetails route)
            return Error(state.Fault, state.PeerCode);
        string target = Target(route.Target);
        return route.State switch
        {
            RouteState.Tunnel => $"{target}正在使用隧道接口。请检查系统 VPN 或网络扩展是否仍在接管连接。",
            RouteState.OtherInterface => $"{target}指向其他网卡。程序不会替换当前出口。请检查有线或其他网络连接。",
            RouteState.OtherGateway => $"{target}指向其他网关。请等待 Wi‑Fi 切换完成后重试。",
            RouteState.OtherSource => "系统选择的本机地址发生变化。请等待 Wi‑Fi 稳定后重试。",
            RouteState.HostUnreachable => "Mac 已接入临时 Wi‑Fi，多次尝试仍无法联系手机。请检查本地网络权限，并确认手机仍在共享。",
            RouteState.NetworkUnreachable => "Mac 暂时无法通过临时 Wi‑Fi 访问手机所在的网络。请等待 Wi‑Fi 稳定后重试。",
            RouteState.Missing => $"{target}尚未就绪。请检查手机的通信共享状态，稍后重试。",
            RouteState.Blocked => $"系统阻止了{target}。请检查当前网络策略。",
            RouteState.Denied => $"macOS 未允许读取{target}。请检查系统的网络访问限制。",
            RouteState.Timeout or RouteState.NoInterface or RouteState.Unreadable =>
                $"暂时无法确认{target}。请等 Wi‑Fi 稳定后重试，若仍失败可导出诊断。",
            _ => Error(state.Fault, state.PeerCode)
        };
    }
    internal static string Error(Fault fault, int? peerCode = null) => fault switch
    {
        Fault.NativeUnavailable => "无法载入系统组件。请将完整应用移到“应用程序”文件夹后重新打开。",
        Fault.Keychain => "无法读写登录钥匙串。请解锁钥匙串并允许 CommShare 访问自己的配对记录。",
        Fault.BadProfile => "本机配对记录不完整。请在设置中忘记手机，然后重新配对。",
        Fault.RadioPermission => "需要蓝牙权限。请在“隐私与安全性”中的“蓝牙”里允许 CommShare。",
        Fault.RadioOff => "请打开 Mac 的蓝牙，解锁手机并打开手机的蓝牙设置。",
        Fault.Discovery => "无法获取蓝牙设备。请检查蓝牙权限。已在系统中配对的手机可从“系统已配对设备”中选择。",
        Fault.RadioLink => "Mac 未能连接手机蓝牙。请解锁手机，打开手机的蓝牙设置页，确认两端系统配对提示后重试。",
        Fault.RadioLinkTimeout => "手机没有及时响应蓝牙连接。请保持手机蓝牙设置页打开，先在 Mac 的“系统设置 → 蓝牙”里配对，然后重试。",
        Fault.ServiceTimeout => "蓝牙服务查询超时。请解锁手机，确认已打开“通信共享”，结束其他正在连接手机的共享任务后重试。",
        Fault.ChannelTimeout => "已找到通信服务，蓝牙数据通道未及时打开。请检查两端的系统配对提示，退出其他共享客户端后重试。",
        Fault.Service => "找不到手机的通信服务。请解锁手机，打开“通信共享”并停留在蓝牙设置页。",
        Fault.RadioOpen => "无法打开蓝牙通道。请将手机靠近 Mac，确认蓝牙可用并退出其他正在连接的共享客户端。",
        Fault.RadioLost => "与手机的蓝牙连接已中断。请检查手机距离与蓝牙开关，然后重新连接。",
        Fault.RadioBusy => "蓝牙通道正忙。请等待其他连接结束后再试。",
        Fault.PairRefused => "手机没有确认本次请求。请重新发起配对，并核对手机上显示的电脑名称。",
        Fault.PairExpired => "配对码已超时。请重新发起配对，输入手机最新显示的六位数字。",
        Fault.PairValidation => "配对验证未通过。请确认手机上的六位配对码与本次请求相符，再重新配对。",
        Fault.PeerIdentity => "当前手机与配对记录不符。请核对所选设备，必要时忘记手机后重新配对。",
        Fault.PeerRejected or Fault.AdditionalProof when peerCode is 16387 or -268435446 or -16777205 =>
            "手机报告配对协议版本不受支持。请导出诊断，保留手机返回码。",
        Fault.AdditionalProof => "手机没有接受当前的独立配对方式。请检查手机端的授权提示。原有配对记录保持不变。",
        Fault.PeerAuthVersion => "手机返回了尚未支持的认证版本。请导出诊断，保留版本号和连接阶段。",
        Fault.Certificate => "本次认证涉及无法核验的设备证书。连接已停止，原有配对记录保持不变。",
        Fault.PeerRejected => "手机拒绝了本次身份验证。请检查手机上的授权提示，导出诊断时保留返回码。",
        Fault.NodeCompression => "无法解读手机发送的压缩设备信息。请导出诊断，保留压缩状态和认证版本。",
        Fault.NodeValidation => "设备信息与本次身份验证不符。连接已停止，原有配对记录保持不变。",
        Fault.AuthRuntime => "本机无法完成认证操作。请导出诊断，保留系统版本和连接阶段。",
        Fault.Authentication => "手机未通过已配对身份验证。请确认另一端仍保留配对记录，必要时重新配对。",
        Fault.AuthenticationTimeout => "身份验证超时。请保持手机解锁并靠近 Mac。",
        Fault.Location => "读取 Wi‑Fi 身份需要定位权限。请在“隐私与安全性”中的“定位服务”里允许 CommShare。",
        Fault.LocalNetwork => "macOS 拒绝了本地网络访问。请在“系统设置 → 隐私与安全性 → 本地网络”中允许 CommShare。",
        Fault.WifiOff => "请打开 Mac 和手机的 Wi‑Fi。手机无需连接路由器。",
        Fault.WifiIdentity => "无法读取无线网卡的有效地址。请检查 Mac 的 Wi‑Fi 状态和定位权限。",
        Fault.WrongNetwork => "连接前的 Wi‑Fi 已变化。程序已暂停切换，请确认当前网络后重试。",
        Fault.GroupTimeout => "手机未及时回复直连请求。请确认 WLAN 和通信共享已开启，同时关闭个人热点和投屏。",
        Fault.GroupRejected => "手机拒绝创建直连网络。请关闭个人热点与投屏，确认通信共享已开启。系统版本也可能限制该连接方式。",
        Fault.GroupInvalid => "手机返回的直连信息与本次连接不符，或使用了尚未支持的格式。已停止加入网络。",
        Fault.GroupBusy => "手机已有其他直连任务。请结束投屏、文件传输或其他设备的共享连接后重试。",
        Fault.Scan => "无法扫描无线网络。请检查定位权限，并确认无线网卡可用。",
        Fault.NetworkMissing => "没有找到手机发出的直连网络。请将设备靠近，并确认手机未退出本次共享。",
        Fault.NetworkMismatch => "无线网络与手机邀请中的接入点或加密方式不符。已停止连接。",
        Fault.Associate => "Mac 未能加入手机的直连网络。请检查手机是否仍在共享，以及系统是否允许普通 Wi‑Fi 客户端加入。",
        Fault.LinkLost => "与手机的共享通道已关闭。请检查手机的通信共享状态后重新连接。",
        Fault.GroupClosed => "手机发出了结束直连的指令。请确认通信共享仍在开启，再重新连接。",
        Fault.GroupChanged => "手机应答中的直连接口与当前连接不符。已停止本次共享，请等 Wi‑Fi 恢复后重新连接。",
        Fault.NetworkChanged => "Mac 的 Wi‑Fi 网卡或接入点已变化。已停止配置，请确认当前网络后重试。",
        Fault.WifiDetached => "Mac 已失去与手机的 Wi‑Fi 连接。请确认手机还在共享，并保持两台设备靠近。",
        Fault.WifiUnconfirmed => "暂时无法确认手机的 Wi‑Fi 信息。请检查 CommShare 的定位权限，保持应用在前台后重试。",
        Fault.HelperExited => "临时网络配置进程提前退出。请重新连接，确认系统允许此操作。",
        Fault.AddressLost => "直连使用的本机地址已失效。请检查 Wi‑Fi 的 IP 设置，再重新连接。",
        Fault.DhcpTimeout => "手机要求自动分配地址，但 Mac 没有及时获得可用地址。请检查 Wi‑Fi 的 IPv4 设置是否为 DHCP。",
        Fault.AdminTimeout => "本次临时网络授权已超时。请重新连接并在系统窗口中确认。",
        Fault.AddressConflict => "手机分配的地址与当前网络冲突。请核对其他网卡和手动 IP 设置。",
        Fault.AdminDenied => "未获得临时网络配置的管理员授权。没有继续使用该连接。",
        Fault.AddressSetup => "无法把手机协商的地址配置到当前 Wi‑Fi。请检查管理员授权和已有的 IP 设置。",
        Fault.TcpUnreachable => "手机的共享服务无法访问。请检查本地网络权限，并确认手机支持此连接方式。",
        Fault.LinkAuthentication => "无线链路的二次认证未完成。请保持蓝牙开启，确认手机仍允许本机连接。",
        Fault.DataChannel => "无法建立共享业务通道。请检查 Mac 防火墙的入站许可和手机的通信共享开关。",
        Fault.MobileDeclined => "手机未允许共享移动数据。请确认手机能通过移动数据上网，再检查通信共享授权。",
        Fault.ChannelOpenTimeout => "手机未及时完成共享通道握手。请保持手机解锁，确认通信共享开启后重试。",
        Fault.SignalTimeout => "等待手机回连超时。请确认手机已开启通信共享，检查 Mac 的本地网络和入站连接权限。",
        Fault.SignalProfile => "手机已回连，但请求的信令通道未通过检查。请保留配对并导出诊断。",
        Fault.UserTimeout => "手机已同意共享，数据通道尚未建立。请检查 CommShare 入站权限。",
        Fault.MobileUnavailable => "手机报告移动数据暂不可用。请核对手机的数据开关、信号和通信共享。",
        Fault.MobileTimeout => "手机没有及时完成移动数据协商。请确认通信共享和移动数据已开启。",
        Fault.RouteTimeout => "手机未及时确认本机的上网地址。请保持通信共享开启后重试。",
        Fault.MobileConfiguration => "手机未返回可用的 IPv4 蜂窝配置。请检查移动数据与 SIM 卡状态。",
        Fault.RouteDenied => "手机没有为 Mac 的实际地址开通上网权限。请重新连接并留意手机上的授权提示。",
        Fault.OtherRoute => "当前出口与手机网络不符。请检查网络连接后重试。",
        Fault.RouteUnreadable => "暂时无法确认系统路由。请等待 Wi‑Fi 稳定后重试。",
        Fault.RouteBlocked => "当前系统路由阻止了连接。请检查网络策略。",
        Fault.RouteMissing => "系统尚未建立所需路由。请确认手机仍在共享，稍后重试。",
        Fault.RouteSetup => "无法确认临时网关。请检查系统路由和管理员授权。",
        Fault.Dns => "手机已连接，但域名解析尚未通过。请检查移动数据与自定义 DNS，或稍后重新验证。",
        Fault.Https => "手机已连接，但未能通过两个站点的 HTTPS 检查。请确认移动数据和系统时间正常。",
        Fault.Restore => "原网络或临时配置未能完全恢复。请打开 Mac 的 Wi‑Fi，核对当前网络后重试恢复。",
        Fault.AutomaticSuspended => "自动连接已暂停。请在面板中手动连接，以确认网络切换或所需的权限。",
        _ => "本次操作没有完成。请查看诊断中的最后一步，再重新尝试。"
    };
    internal static string Summary(Phase stage) => stage switch
    {
        Phase.Loading => "配对记录保存在这台 Mac 的登录钥匙串中。",
        Phase.OpeningRadio or Phase.Authenticate => "请保持两台设备的蓝牙开启，并将手机放在 Mac 附近。",
        Phase.WaitingForInquiry => "正在等待 macOS 结束上一轮搜索，随后会自动连接所选手机。",
        Phase.LinkingRadio => "请解锁手机并保持蓝牙设置页打开。如系统请求配对，请核对两端提示。",
        Phase.QueryingService or Phase.TargetingService => "请保持手机的“通信共享”开启，等待 Mac 确认服务是否可用。",
        Phase.OpeningRfcomm => "已找到通信服务。请保持手机解锁，留意两端的蓝牙配对提示。",
        Phase.RadioReady => "已连接手机蓝牙，正在准备身份确认。",
        Phase.ConfirmPhone => "解锁手机，核对电脑名称，然后允许本次配对。",
        Phase.EnterPin => "只使用手机当前显示的六位数字。配对码不会保存。",
        Phase.PairProof or Phase.VerifyPairing => "手机身份验证成功后，配对记录会保存到本机钥匙串。",
        Phase.QueryGroup or Phase.AskGroup => "手机将创建临时直连网络。个人热点请保持关闭。",
        Phase.AuthorizeAhead => "授权只用于本次连接的临时地址。确认后才会请求手机创建网络。",
        Phase.Joining or Phase.Addressing or Phase.WaitingAddress => "保持 Wi‑Fi 开启。获得可用地址后将自动继续。",
        Phase.AuthorizeAddress => "请在系统窗口确认。若手机在等待时断开，重试时可选“先授权再连接”。",
        Phase.ApplyAddress or Phase.ConfirmAddress => "正在核对临时 Wi‑Fi 和本机地址。请暂时不要切换网络。",
        Phase.LinkAuthentication or Phase.OpenChannel => "如系统询问，请允许本地网络访问和入站连接。",
        Phase.RequestMobile or Phase.AuthorizeRoute => "请留意手机上的授权提示，并保持移动数据开启。",
        Phase.ConfigureRoute or Phase.VerifyInternet => "正在检查 IPv4 出口、域名解析和两个站点的 HTTPS 连接。",
        Phase.Online => "已验证 IPv4 经手机上网。使用期间会消耗手机流量。",
        Phase.Restoring => "正在释放共享并检查此前的 Wi‑Fi，请稍候。",
        _ => "连接期间会临时切换 Wi‑Fi，停止后尝试恢复原网络。"
    };
    internal static string Rate(long bytes) => bytes switch
    {
        < 0 => "—",
        < 1024 => $"{bytes} B/s",
        < 1048576 => $"{bytes / 1024d:0.#} KB/s",
        _ => $"{bytes / 1048576d:0.0} MB/s"
    };
    internal static string Duration(long since)
    {
        var time = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - since));
        return $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";
    }
}
