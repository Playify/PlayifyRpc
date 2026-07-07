using JetBrains.Annotations;
using PlayifyRpc.Internal;
using PlayifyRpc.Internal.Data;
using PlayifyRpc.Server.Connections;
using PlayifyRpc.Types;
using PlayifyRpc.Types.Data.Objects;
using PlayifyRpc.Types.Exceptions;
using PlayifyRpc.Types.Functions;
using PlayifyUtility.Loggers;
using PlayifyUtility.Utils.Extensions;

namespace PlayifyRpc.Server;

[PublicAPI]
internal class ServerRpc(RpcServer server){//Class is registered as "Rpc" from Server
	const string RpcConnectionName = "<<RPC>>";

	public RpcObject? GetObjectWithFallback(params string[] types){
		foreach(var s in types)
			if(server.Exists(s))
				return new RpcObject(s);
		return null;
	}

	public int CheckTypes(params string[] types)=>server.GetAllTypes().Intersect(types).Count();

	public bool CheckType(string type)=>server.Exists(type);

	public Task ListenType(FunctionCallContext ctx,string type)=>server.Listen(ctx,type);

	public async Task ListenTypes(FunctionCallContext ctx){
		using var _=server.AllTypesListeners.Add(ctx);
		foreach(var s in server.GetAllTypes())
			ctx.SendMessage(s,true);
		await ctx.TaskRaw;
	}

	public string[] GetAllTypes()=>server.GetAllTypes().OrderBy(s=>s).ToArray();

	public string[] GetAllConnections(){
		lock(server.Connections) return server.Connections.Select(c=>c.PrettyName).OrderBy(s=>s).ToArray();
	}

	public async Task<StringMap<string>> GetConnectionVersions(){
		Task<(string PrettyName,string version)[]> task;
		lock(server.Connections)
			task=Task.WhenAll(server.Connections.Select(async c=>{
				try{
					return (c.PrettyName,await new RpcObject("$"+c.Id).GetRpcVersion(server));
				} catch(RpcMetaMethodNotFoundException){
					return (c.PrettyName,"Old Version");
				} catch(RpcException e){
					return (c.PrettyName,"Error:"+e);
				}
			}));
		var map=new StringMap<string>{{RpcConnectionName,Rpc.Version}};
		foreach(var (prettyName,version) in (await task).OrderBy(t=>t.PrettyName))
			map.Add(prettyName,version);
		return map;
	}

	public async Task<StringMap<string[]>> GetUsedVersions(){
		var versions=await GetConnectionVersions();

		var map=new StringMap<string[]>();
		foreach(var grouping in versions.ToLookup(kv=>kv.Value,kv=>kv.Key).OrderBy(g=>g.Key))
			map.Add(grouping.Key,grouping.ToArray());
		return map;
	}

	public StringMap<int> GetStatistics(){
		var result=new StringMap<int>();
		var referenced=new HashSet<ServerConnection?>();
		lock(server.Connections)
			foreach(var connection in server.Connections)
				connection.Statistics(Add,c=>referenced.Add(c));
		Add("referenced",referenced.Count);

		server.Statistics(Add);

		var exec=ServerConnection.MessageToExecutorCount;
		var send=ServerConnection.MessageToSenderCount;
		Add("messages",exec+send);
		Add("messagesToExecutor",exec);
		Add("messagesToSender",send);
		return result;

		void Add(string property,int count)=>result[property]=result.TryGetValue(property,out var already)?already+count:count;
	}

	public StringMap<string[]> GetRegistrations(bool includeHidden=false){
		lock(server.Connections){
			var map=new StringMap<string[]>{
				{
					RpcConnectionName,(includeHidden
						    ?server.ServerTypes.Keys
						    :server.ServerTypes.Keys.Where(t=>!t.StartsWith("$")))
					   .OrderBy(s=>s).ToArray()
				},
			};
			foreach(var c in server
			                 .Connections
			                 .OrderBy(c=>c.PrettyName))
				lock(c.Types)
					map.Add(c.PrettyName,(includeHidden
						                      ?c.Types
						                      :c.Types.Where(t=>t!="$"+c.Id))
					                     .OrderBy(s=>s)
					                     .ToArray());
			return map;
		}
	}

	public string GetEnvName()=>server.ServerName;

	#region Clones from Rpc class
	public Task<RpcDataPrimitive> CallFunction(FunctionCallContext ctx,string type,string method,params RpcDataPrimitive[] args){
		if(type==null) throw new NullReferenceException("Type is null");
		var call=server.CallFunctionRaw(type,method,args).WithCancellation(ctx.CancellationToken);
		call.AddMessageListenerRaw(msg=>ctx.SendMessageRaw(msg));
		ctx.AddMessageListenerRaw(msg=>call.SendMessageRaw(msg));

		return call.TaskRaw;
	}

	public async Task<string> EvalString(FunctionCallContext ctx,string expression,bool pretty=true)=>(await Evaluate.EvalObject(server,ctx,expression)).ToString(pretty);
	public Task<RpcDataPrimitive> EvalObject(FunctionCallContext ctx,string expression)=>Evaluate.EvalObject(server,ctx,expression);
	public Task ListenCalls(FunctionCallContext ctx)=>server.ListenAllCalls.Listen(ctx);
	#endregion

	#region Extension Methods (otherwise only available in eval using specialized syntax)
	public bool Exists(string type)=>CheckType(type);
	public Task<string[]> GetMethods(string type)=>new RpcObject(type).GetMethods(server);
	public Task<RpcFunction[]> GetFunctions(string type)=>new RpcObject(type).GetFunctions(server);
	public Task<(string[] parameters,string returns)[]> GetMethodSignatures(string type,string method,ProgrammingLanguage lang=ProgrammingLanguage.CSharp)=>new RpcFunction(type,method).GetSignatures(server,lang);

	public Task<string> GenerateCode(string type,ProgrammingLanguage lang=ProgrammingLanguage.CSharp)=>RpcTypeStringifier.GenerateClass(server,new RpcObject(type),lang);
	#endregion

	#region Test functions
	public static void Void(params object?[] o){}

	public static object? Return(object? o)=>o;
	public static object?[] ReturnArguments(params object?[] o)=>o;
	public static void Throw(string? msg=null)=>throw new Exception(msg);

	public static async Task MsgRespond(FunctionCallContext ctx){
		await foreach(var primitives in ctx)
			ctx.SendMessageRaw(primitives);
	}
	#endregion

	#region Logging
	public async Task LogLevel(FunctionCallContext ctx,Logger.LogLevel level,params RpcDataPrimitive[] args){
		var caller=await ctx.GetCaller().Catch(_=>null!);
		Rpc.Logger.WithName(caller).Log(level,server.ReceiveLog(caller,level,args));
	}

	public async Task ListenLogs(FunctionCallContext ctx){
		using var _=server.LoggerListeners.Add(ctx);
		await ctx.TaskRaw;
	}

	public Task Log(FunctionCallContext ctx,params RpcDataPrimitive[] args)=>LogLevel(ctx,Logger.LogLevel.Log,args);
	public Task LogLog(FunctionCallContext ctx,params RpcDataPrimitive[] args)=>LogLevel(ctx,Logger.LogLevel.Log,args);
	public Task LogSpecial(FunctionCallContext ctx,params RpcDataPrimitive[] args)=>LogLevel(ctx,Logger.LogLevel.Special,args);
	public Task LogDebug(FunctionCallContext ctx,params RpcDataPrimitive[] args)=>LogLevel(ctx,Logger.LogLevel.Debug,args);
	public Task LogInfo(FunctionCallContext ctx,params RpcDataPrimitive[] args)=>LogLevel(ctx,Logger.LogLevel.Info,args);
	public Task LogWarning(FunctionCallContext ctx,params RpcDataPrimitive[] args)=>LogLevel(ctx,Logger.LogLevel.Warning,args);
	public Task LogError(FunctionCallContext ctx,params RpcDataPrimitive[] args)=>LogLevel(ctx,Logger.LogLevel.Error,args);
	public Task LogCritical(FunctionCallContext ctx,params RpcDataPrimitive[] args)=>LogLevel(ctx,Logger.LogLevel.Critical,args);
	#endregion

}