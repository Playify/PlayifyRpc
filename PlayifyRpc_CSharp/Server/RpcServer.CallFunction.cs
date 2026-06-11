using System.Collections.Concurrent;
using PlayifyRpc.Connections;
using PlayifyRpc.Internal.Data;
using PlayifyRpc.Types.Exceptions;
using PlayifyRpc.Types.Functions;
using PlayifyRpc.Types.Invokers;
using PlayifyUtility.Streams.Data;
using PlayifyUtility.Utils.Extensions;

namespace PlayifyRpc.Server;

internal partial class RpcServer{
	internal readonly ConcurrentDictionary<int,PendingCallRawData> ActiveRequests=[];
	internal readonly ConcurrentDictionary<int,FunctionCallContext> CurrentlyExecuting=[];
	private int _nextId;

	internal PendingCall<T> CallFunction<T>(string? type,string? method,params object?[] args){
		if(args.Any(o=>o is FunctionCallContext)){
			var call=CallFunction<T>(type,method,args.Where(o=>o is not FunctionCallContext).ToArray());
			foreach(var context in args.OfType<FunctionCallContext>()) call.Pipe(context);
			return call;
		}

		List<Action>? list=null;
		var already=new RpcDataPrimitive.Already(a=>(list??=[]).Add(a));
		var pendingCall=CallFunctionRaw(type,method,RpcDataPrimitive.FromArray(args,already));
		if(list!=null) pendingCall.Finally(()=>list.ForEach(a=>a()));
		return pendingCall.Cast<T>();
	}

	internal PendingCall<RpcDataPrimitive> CallFunctionRaw(string? type,string? method,RpcDataPrimitive[] args){
		ListenAllCalls.Broadcast(type,method,args);
		
		var rawData=new PendingCallRawData(type,method,args);
		var call=new PendingCall<RpcDataPrimitive>(rawData,null);

		if(type==null||!Types.TryGetValue(type,out var connection)){
			rawData.Reject(new RpcTypeNotFoundException(type));
			return call;
		}

		if(connection==null){
			if(ServerTypes.TryGetValue(type,out var invoker))
				return Invoker.CallLocal(invoker.Invoke,type,method,args);
			rawData.Reject(new RpcTypeNotFoundException(type));
			return call;
		}

		var buff=new DataOutputBuff();
		var action=connection.CallFromServer(out var callId);
		try{
			buff.WriteByte((byte)PacketType.FunctionCall);
			buff.WriteLength(callId);
			buff.WriteString(type);
			buff.WriteString(method);
			var already=new Dictionary<RpcDataPrimitive,int>();
			buff.WriteArray(args,d=>d.Write(buff,already));

		} catch(Exception e){
			rawData.Reject(e);
			return call;
		}

		rawData.SendFunc=msgArgs=>{
			if(rawData.Finished) return;
			var msg=new DataOutputBuff();
			msg.WriteByte((byte)PacketType.MessageToExecutor);
			msg.WriteLength(callId);
			var already=new Dictionary<RpcDataPrimitive,int>();
			buff.WriteArray(msgArgs,d=>d.Write(buff,already));

			connection.SendRaw(msg);
		};
		rawData.CancelFunc=()=>{
			if(rawData.Finished) return;
			var msg=new DataOutputBuff();
			msg.WriteByte((byte)PacketType.FunctionCancel);
			msg.WriteLength(callId);

			connection.SendRaw(msg);
		};

		var serverCallId=Interlocked.Increment(ref _nextId);
		ActiveRequests.TryAdd(serverCallId,rawData);
		action(serverCallId);
		connection.SendRaw(buff).Catch(rawData.Reject);

		return call;
	}

	internal int CallServer(FunctionCallContext ctx){
		var serverCallId=Interlocked.Increment(ref _nextId);
		CurrentlyExecuting.TryAdd(serverCallId,ctx);
		return serverCallId;
	}
}