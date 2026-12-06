using System.IO.Pipes;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using Monitor.Core.SensorHost;

namespace Monitor.App.SensorHost;

/// <summary>
/// センサー ホストとのパイプの作り方（B-19、§4.1）。UI がサーバー、センサー ホストがクライアント。
/// UI はホストを起動する前にパイプを作るので、同じユーザーの別のプロセスが名前を先取りすることはできない。
/// </summary>
internal static class SensorHostPipe
{
    /// <summary>このビルドの ID（<c>Monitor.App</c> モジュールの MVID）。UI とホストは同じ exe なので、通常は一致する（§4.5）。</summary>
    public static Guid BuildId { get; } = typeof(SensorHostPipe).Module.ModuleVersionId;

    /// <summary>表示用のバージョン。</summary>
    public static string Version { get; } =
        typeof(SensorHostPipe).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(SensorHostPipe).Assembly.GetName().Version?.ToString()
        ?? "unknown";

    /// <summary>
    /// サーバーのパイプを作る。最大インスタンス数 1、<see cref="PipeOptions.FirstPipeInstance"/>（同名が既にあれば失敗）、非同期。
    /// DACL は現在のユーザーの SID に読み書きを許可し、NETWORK（<c>S-1-5-2</c>）を拒否する。Everyone や Administrators には与えない。
    /// センサー ホストは昇格しても同じユーザーの SID なので接続できる。
    /// </summary>
    public static NamedPipeServerStream CreateServer(string pipeName)
    {
        if (!SensorHostArguments.IsValidPipeName(pipeName))
        {
            throw new ArgumentException("invalid sensor host pipe name", nameof(pipeName));
        }

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            inBufferSize: ThermalWire.BufferSize,
            outBufferSize: ThermalWire.BufferSize,
            CreateSecurity());
    }

    internal static PipeSecurity CreateSecurity()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier user = identity.User ?? throw new InvalidOperationException("current user SID is unavailable");
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return security;
    }

    /// <summary>
    /// クライアント（センサー ホスト）としてパイプを開く。<see cref="TokenImpersonationLevel.Identification"/> で開き、
    /// 中の整合性レベルのサーバーが <c>ImpersonateNamedPipeClient</c> で昇格したトークンを使うことを防ぐ。
    /// </summary>
    public static NamedPipeClientStream CreateClient(string pipeName) =>
        new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
}
