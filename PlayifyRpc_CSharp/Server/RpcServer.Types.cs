using System.Collections.Concurrent;
using PlayifyRpc.Server.Connections;
using PlayifyRpc.Types.Functions;
using PlayifyRpc.Types.Invokers;
using PlayifyRpc.Utils;
using PlayifyUtility.Utils.Extensions;

namespace PlayifyRpc.Server;

internal partial class RpcServer{
	internal readonly RpcListenerSet AllTypesListeners=[];
	private readonly ConcurrentDictionary<string,RpcListenerSet> TypesListeners=new();
	private readonly ConcurrentDictionary<string,ServerConnection?> Types=new();
	internal readonly ConcurrentDictionary<string,Invoker> ServerTypes=new();

	internal bool Register(string type,ServerConnection? con){
		if(!Types.TryAdd(type,con)) return false;
		AllTypesListeners.SendAll(type,true);

		if(TypesListeners.TryGetValue(type,out var set))
			set.SendAll(true);

		return true;
	}

	internal bool Unregister(string type,ServerConnection con){
		if(!Types.TryRemove(type,con)) return false;

		AllTypesListeners.SendAll(type,false);

		if(TypesListeners.TryGetValue(type,out var set))
			set.SendAll(false);

		return true;
	}

	internal bool Register(string type,Invoker invoker){
		if(!Types.TryAdd(type,null)) return false;
		ServerTypes.TryAdd(type,invoker);
		
		AllTypesListeners.SendAll(type,true);
		if(TypesListeners.TryGetValue(type,out var set))
			set.SendAll(true);

		return true;
	}

	internal bool Unregister(string type,Invoker invoker){
		if(!ServerTypes.TryRemove(type,invoker)) return false;
		Types.TryRemove(type,null);
		
		AllTypesListeners.SendAll(type,false);
		if(TypesListeners.TryGetValue(type,out var set))
			set.SendAll(false);

		return true;
	}

	internal ICollection<string> GetAllTypes()=>Types.Keys;

	internal bool TryGet(string type,out ServerConnection? handler)=>Types.TryGetValue(type,out handler);

	internal bool Exists(string type)=>Types.ContainsKey(type);

	internal async Task Listen(FunctionCallContext ctx,string type){
		RpcListenerSet set;
		IDisposable d;
		lock(TypesListeners){
			set=TypesListeners.GetOrAdd(type,_=>[]);
			d=set.Add(ctx);
		}

		try{
			ctx.SendMessage(Exists(type));
			await ctx.TaskRaw;
		} finally{
			lock(TypesListeners){
				d.Dispose();
				if(set.IsEmpty)
					TypesListeners.TryRemove(type,set);
			}
		}
	}

	public void Statistics(Action<string,int> values){
		values("callId_server",_nextId);
		values("types_server",ServerTypes.Count);
		values("activeRequests_server",ActiveRequests.Count);
		values("activeExecutions_server",CurrentlyExecuting.Count);
	}
}