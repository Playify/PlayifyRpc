using PlayifyRpc.Internal.Data;
using PlayifyRpc.Server.Connections;
using PlayifyRpc.Types.Data.Objects;
using PlayifyRpc.Types.Invokers;
using PlayifyRpc.Utils;
using PlayifyUtility.Loggers;

namespace PlayifyRpc.Server;

internal partial class RpcServer{
	public readonly string ServerName;
	
	internal readonly HashSet<ServerConnection> Connections=[];
	internal readonly ListenAllCalls ListenAllCalls=new();
	internal readonly ServerRpc ServerRpc;


	public RpcServer(string name){
		ServerName=name;
		ServerRpc=new ServerRpc(this);
		Register("Rpc",new TypeInvoker(ServerRpc));
	}

	#region Logging
	internal readonly RpcListenerSet LoggerListeners=[];


	internal string ReceiveLog(string? caller,Logger.LogLevel level,RpcDataPrimitive[] args){
		var msg=RpcServerLogger.MessageFromArray(args);
		LoggerListeners.SendAll(new StringMap{
			{"caller",caller},
			{"level",level},
			{"msg",msg},
			{"args",args},
		});
		return msg;
	}
	#endregion

}