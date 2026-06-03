using System.Collections.Concurrent;
using JetBrains.Annotations;
using PlayifyRpc.Internal.Data;
using PlayifyRpc.Types.Exceptions;
using PlayifyRpc.Types.Functions;

namespace PlayifyRpc.Types.Invokers;

[PublicAPI]
public abstract partial class Invoker{
	private static readonly ConcurrentDictionary<string,RpcInvoker.MethodCandidate> MetaCache=new();

	protected internal Task<RpcDataPrimitive> Invoke(FunctionCallContext ctx){
		if(ctx.Method!=null) return DynamicInvoke(ctx.Type,ctx.Method,ctx.Args??[],ctx);
		if(ctx.Args==null) throw new RpcMetaMethodNotFoundException(null,null);

		var meta=ctx.Args.Length<1?null:ctx.Args[0].To<string>();

		//Meta calls, using null as method
		var candidate=MetaCache.GetOrAdd(meta??"",_=>
			RpcInvoker.MethodCandidate.Create(
				((Delegate)(meta switch{
						           "M"=>GetMethods,
						           "S"=>GetMethodSignaturesBase,
						           "V"=>GetRpcVersion,
						           _=>throw new RpcMetaMethodNotFoundException(ctx.Type,meta),
					           })).Method)??throw new RpcMetaMethodNotFoundException(ctx.Type,meta));

		return RpcInvoker.InvokeThrow(this,[candidate],ctx.Args.Skip(1).ToArray(),msg=>new RpcMetaMethodNotFoundException(ctx.Type,meta,msg),ctx);
	}

	protected ValueTask<(string[] arguments,string returns)[]> GetMethodSignaturesBase(FunctionCallContext ctx,string? method,ProgrammingLanguage lang=ProgrammingLanguage.CSharp){
		if(method!=null) return GetMethodSignatures(ctx.Type,method,lang);
		return new ValueTask<(string[] arguments,string returns)[]>([
			..RpcTypeStringifier.MethodSignatures(GetMethods,lang,"M"),
			..RpcTypeStringifier.MethodSignatures(GetMethodSignaturesBase,lang,"S"),
			..RpcTypeStringifier.MethodSignatures(GetRpcVersion,lang,"V"),
		]);
	}


	protected abstract Task<RpcDataPrimitive> DynamicInvoke(string? type,string method,RpcDataPrimitive[] args,FunctionCallContext ctx);
	protected abstract ValueTask<string[]> GetMethods();

	protected virtual ValueTask<string> GetRpcVersion()=>new(Rpc.Version);

	protected abstract ValueTask<(string[] parameters,string returns)[]> GetMethodSignatures(string? type,string method,ProgrammingLanguage lang);
}