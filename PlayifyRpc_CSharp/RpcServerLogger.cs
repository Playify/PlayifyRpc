using System.Diagnostics;
using JetBrains.Annotations;
using PlayifyRpc.Internal.Data;
using PlayifyRpc.Types;
using PlayifyRpc.Types.Functions;
using PlayifyRpc.Types.Invokers;
using PlayifyUtility.Loggers;
using PlayifyUtility.Utils.Extensions;

namespace PlayifyRpc;

[RpcSetup]
[PublicAPI]
public static class RpcServerLogger{
	static RpcServerLogger(){
		RpcData.Register<Logger.LogLevel>(
			(value,_,_)=>new RpcDataPrimitive(Array.IndexOf(LogLevels,value)),
			(primitive,_,_)=>primitive.IsNumber(0,LogLevels.Length-1,out var i)?LogLevels[i]:RpcData.ContinueWithNext,
			(_,_)=>"Logger.LogLevel"
		);
	}

	private static readonly Logger.LogLevel[] LogLevels=[
		Logger.LogLevel.Log,
		Logger.LogLevel.Special,
		Logger.LogLevel.Debug,
		Logger.LogLevel.Info,
		Logger.LogLevel.Warning,
		Logger.LogLevel.Error,
		Logger.LogLevel.Critical,
	];

	public static async void LogLevel(Logger.LogLevel level,params object?[] msg){
		try{
			List<Action>? list=null;
			var already=new RpcDataPrimitive.Already(a=>(list??=[]).Add(a));
			var args=RpcDataPrimitive.FromArray(msg,already);
			try{
				await Invoker.CallFunctionRaw(null,"L",[RpcDataPrimitive.From(level,already),..args]);
			} catch(Exception e){
				Rpc.Logger.WithName("RpcServerLogger(Fallback)").Log(level,MessageFromArray(args));
				System.Diagnostics.Debug.Print("RpcServerLogger failed to send due to "+e);
			} finally{
				list?.ForEach(a=>a());
			}
		} catch(Exception e){
			var critical="RpcServerLogger failed to send due to "+e;
			Rpc.Logger.WithName("RpcServerLogger").Critical(critical);
			System.Diagnostics.Debug.Print(critical);
		}
	}

	public static void Log(params object?[] msg)=>LogLevel(Logger.LogLevel.Log,msg);
	public static void Special(params object?[] msg)=>LogLevel(Logger.LogLevel.Special,msg);
	public static void Debug(params object?[] msg)=>LogLevel(Logger.LogLevel.Debug,msg);
	public static void Info(params object?[] msg)=>LogLevel(Logger.LogLevel.Info,msg);
	public static void Warning(params object?[] msg)=>LogLevel(Logger.LogLevel.Warning,msg);
	public static void Error(params object?[] msg)=>LogLevel(Logger.LogLevel.Error,msg);
	public static void Critical(params object?[] msg)=>LogLevel(Logger.LogLevel.Critical,msg);

	/// Only prints if Debugger.IsAttached
	public static void Debugging(params object?[] msg){
		if(Debugger.IsAttached) Debug(msg);
	}


	public static PendingCall ListenLogs()=>Rpc.CallFunction("Rpc","ListenLogs");


	#region Internal
	internal static string MessageFromArray(RpcDataPrimitive[] args)
		=>args.All(a=>a.IsString(out _))
			  ?args.Select(a=>a.IsString(out var s)?s:"").Join(" ")
			  :args.Join(' ');
	#endregion

}