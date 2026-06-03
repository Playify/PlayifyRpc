using PlayifyRpc.Internal.Data;
using PlayifyRpc.Server.Connections;
using PlayifyRpc.Types.Data.Objects;
using PlayifyRpc.Types.Functions;
using PlayifyRpc.Utils;
using PlayifyUtility.Streams.Data;

namespace PlayifyRpc.Server;

internal class ListenAllCalls{
	private readonly RpcListenerSet _listening=[];

	internal async Task Listen(FunctionCallContext ctx){
		using var _=_listening.Add(ctx);
		await ctx.TaskRaw;
	}

	internal void Broadcast(ServerConnection respondTo,string? type,DataInputBuff data)=>_listening.SendLazySingle(()=>{
		var clone=data.Clone();

		var method=clone.ReadString();

		var (b,off,len)=clone.GetBufferOffsetAndLength();
		var argsBytes=new byte[len];
		Array.Copy(b,off,argsBytes,0,len);


		var msg=new StringMap{
			{"name",respondTo.Name},
			{"id",respondTo.Id},
			{"prettyName",respondTo.PrettyName},
			{"type",type},
			{"method",method},
			{"argsBytes",argsBytes},
		};

		try{
			msg.Add("args",RpcDataPrimitive.ReadArray(clone));
		} catch(Exception e){
			msg.Add("argsError",e);
		}
		return msg;
	});

	internal void Broadcast(string? type,string? method,RpcDataPrimitive[] args)=>_listening.SendLazySingle(()=>{
		var buff=new DataOutputBuff();

		var msg=new StringMap{
			{"name",Rpc.Name},
			{"id",Rpc.Id},
			{"prettyName",Rpc.PrettyName},
			{"type",type},
			{"method",method},
			{"args",args},
		};

		try{
			var already=new Dictionary<RpcDataPrimitive,int>();
			buff.WriteArray(args,d=>d.Write(buff,already));
			msg.Add("argsBytes",buff.ToByteArray());
		} catch(Exception e){
			msg.Add("argsError",e);
		}
		return msg;
	});
}