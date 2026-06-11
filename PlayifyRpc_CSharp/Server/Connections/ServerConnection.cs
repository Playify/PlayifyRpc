using System.Collections.Concurrent;
using System.Net;
using System.Text;
using PlayifyRpc.Connections;
using PlayifyRpc.Internal.Data;
using PlayifyRpc.Types.Exceptions;
using PlayifyRpc.Types.Functions;
using PlayifyRpc.Types.Invokers;
using PlayifyUtility.Loggers;
using PlayifyUtility.Streams.Data;
using PlayifyUtility.Utils;
using PlayifyUtility.Utils.Extensions;

namespace PlayifyRpc.Server.Connections;

internal abstract class ServerConnection:AnyConnection,IAsyncDisposable{
	internal readonly RpcServer Server;
	private readonly ConcurrentDictionary<int,(ServerConnection? respondTo,int respondId)> _activeRequests=new();
	private readonly ConcurrentDictionary<int,(ServerConnection? respondFrom,int respondId)> _currentlyExecuting=new();
	internal readonly HashSet<string> Types=[];
	internal static int MessageToExecutorCount;
	internal static int MessageToSenderCount;
	private readonly ServerInvoker _invoker;
	private int _nextId;

	public Logger Logger{get;private set;}

	protected ServerConnection(RpcServer server,string? id){
		Server=server;
		Id=id??"???";
		Logger=Rpc.Logger;
		Name=null;

		_invoker=new ServerInvoker(this);

		if(id==null) return;
		ServerConnection[] toKick;
		lock(server.Connections){
			toKick=server.Connections.Where(c=>c.Id==id).ToArray();
			server.Connections.Add(this);
		}

		TaskUtils.WhenAll(toKick.Select(k=>{
			k.Logger.Warning("Kicked, new client with same id joined.");
			return k.DisposeAsync();
		})).AsTask().Background();


		if(!server.Register("$"+Id,this)){
			ForceUnregister();
			throw new Exception("Cannot register internal rpc-type");
		}
		Types.Add("$"+id);
	}

	//Used when the constructor fails
	protected void ForceUnregister(){
		lock(Server.Connections) Server.Connections.Remove(this);

		lock(Types){
			Types.RemoveWhere(s=>Server.Unregister(s,this));
			if(Types.Count==0) return;

			Logger.Error("Error unregistering all. Types could not be unregistered properly: "+Types.Select(t=>$"\"{t}\"").Join(","));
			Types.Clear();
		}
	}

	#region Connection
	private bool _disposed;

	public virtual async ValueTask DisposeAsync(){
		if(_disposed) return;
		_disposed=true;
		GC.SuppressFinalize(this);

		ForceUnregister();


		var exception=new RpcConnectionException("Connection closed by "+PrettyName);
		var task=Task.WhenAll(_activeRequests.Values.Select(t=>{
			                                     if(t.respondTo!=null) return t.respondTo.Reject(t.respondId,exception);
			                                     if(Server.ActiveRequests.TryRemove(t.respondId,out var pending))
				                                     pending.Reject(exception);
			                                     return Task.CompletedTask;
		                                     })
		                                     .Concat(_currentlyExecuting.Values.Select(t=>{
			                                     if(t.respondFrom!=null) return t.respondFrom.CancelRaw(t.respondId,null);
			                                     if(Server.CurrentlyExecuting.TryRemove(t.respondId,out var ctx))
				                                     ctx.CancelSelf();
			                                     return Task.CompletedTask;
		                                     })));
		_activeRequests.Clear();
		_currentlyExecuting.Clear();

		await task;
	}

	protected override void RespondedToCallId(int callId){
		_currentlyExecuting.TryRemove(callId,out _);
	}

	protected async Task Receive(DataInputBuff data){
		var packetType=(PacketType)data.ReadByte();
		switch(packetType){
			case PacketType.FunctionCall:{
				var callId=data.ReadLength();
				var type=data.ReadString();

				Server.ListenAllCalls.Broadcast(this,type,data);

				if(type==null) await CallServer(null,_invoker,data,callId);
				else{
					if(!Server.TryGet(type,out var handler))
						await Reject(callId,new RpcTypeNotFoundException(type));
					else if(handler!=null){
						var task=handler.ForwardFunctionCall(type,data,this,callId,out var sentId);
						_currentlyExecuting.TryAdd(callId,(handler,sentId));
						await task;
					} else if(Server.ServerTypes.TryGetValue(type,out var invoker))
						await CallServer(type,invoker,data,callId);
					else
						await Reject(callId,new RpcTypeNotFoundException(type));
				}
				break;
			}
			case PacketType.FunctionSuccess:{
				var callId=data.ReadLength();
				if(!_activeRequests.TryRemove(callId,out var tuple))
					Logger.Warning($"Invalid State: No ActiveRequest[{callId}] ({packetType})");
				else if(tuple.respondTo!=null)
					try{
						await tuple.respondTo.ResolveRaw(tuple.respondId,data);
					} catch(Exception){
						await tuple.respondTo.DisposeAsync();
					}
				else if(!Server.ActiveRequests.TryRemove(tuple.respondId,out var pending))
					Logger.Warning($"Invalid State: No ActiveRequest[{callId}] ({packetType})");
				else
					try{
						var already=new Dictionary<int,RpcDataPrimitive>();
						pending.Resolve(RpcDataPrimitive.Read(data,already));
					} catch(Exception e){
						pending.Reject(new RpcDataException($"Error reading binary stream ({packetType})",e));
					}
				break;
			}
			case PacketType.FunctionError:{
				var callId=data.ReadLength();
				if(!_activeRequests.TryRemove(callId,out var tuple))
					Logger.Warning($"Invalid State: No ActiveRequest[{callId}] ({packetType})");
				else if(tuple.respondTo!=null)
					try{
						await tuple.respondTo.RejectRaw(tuple.respondId,data);
					} catch(Exception){
						await tuple.respondTo.DisposeAsync();
					}
				else if(!Server.ActiveRequests.TryRemove(tuple.respondId,out var pending))
					Logger.Warning($"Invalid State: No ActiveRequest[{callId}] ({packetType})");
				else
					try{
						pending.Reject(RpcException.Read(data));
					} catch(Exception e){
						pending.Reject(new RpcDataException($"Error reading binary stream ({packetType})",e));
					}
				break;
			}
			case PacketType.FunctionCancel:{
				var callId=data.ReadLength();
				if(!_currentlyExecuting.TryGetValue(callId,out var tuple))
					Logger.Warning($"Invalid State: No ActiveExecution[{callId}] ({packetType})");
				else if(tuple.respondFrom!=null)
					try{
						await tuple.respondFrom.CancelRaw(tuple.respondId,data);
					} catch(Exception){
						await tuple.respondFrom.DisposeAsync();
					}
				else if(!Server.CurrentlyExecuting.TryRemove(tuple.respondId,out var ctx)){
					//Already finished executing.
				} else ctx.CancelSelf();
				break;
			}
			case PacketType.MessageToExecutor:{
				var callId=data.ReadLength();
				if(!_currentlyExecuting.TryGetValue(callId,out var tuple))
					Logger.Warning($"Invalid State: No ActiveExecution[{callId}] ({packetType})");
				else if(tuple.respondFrom!=null)
					try{
						Interlocked.Increment(ref MessageToExecutorCount);

						var buff=new DataOutputBuff();
						buff.WriteByte((byte)PacketType.MessageToExecutor);
						buff.WriteLength(tuple.respondId);
						buff.Write(data);
						await tuple.respondFrom.SendRaw(buff);
					} catch(Exception){
						await tuple.respondFrom.DisposeAsync();
					}
				else if(!Server.CurrentlyExecuting.TryGetValue(tuple.respondId,out var ctx))
					Logger.Warning($"Invalid State: No CurrentlyExecuting[{callId}] ({packetType})");
				else{
					Interlocked.Increment(ref MessageToExecutorCount);
					ctx.MessageQueue.DoReceiveMessage(RpcDataPrimitive.ReadArray(data));
				}
				break;
			}
			case PacketType.MessageToCaller:{
				var callId=data.ReadLength();
				if(!_activeRequests.TryGetValue(callId,out var tuple))
					Logger.Warning($"Invalid State: No ActiveRequest[{callId}] ({packetType})");
				else if(tuple.respondTo!=null)
					try{
						Interlocked.Increment(ref MessageToSenderCount);

						var buff=new DataOutputBuff();
						buff.WriteByte((byte)PacketType.MessageToCaller);
						buff.WriteLength(tuple.respondId);
						buff.Write(data);
						await tuple.respondTo.SendRaw(buff);
					} catch(Exception){
						await tuple.respondTo.DisposeAsync();
					}
				else if(!Server.ActiveRequests.TryGetValue(tuple.respondId,out var pending))
					Logger.Warning($"Invalid State: No ActiveRequests[{callId}] ({packetType})");
				else{
					Interlocked.Increment(ref MessageToSenderCount);
					pending.MessageQueue.DoReceiveMessage(RpcDataPrimitive.ReadArray(data));
				}

				break;
			}
			default:throw new ProtocolViolationException("Received invalid rpc-packet");
		}
	}
	#endregion


	#region Calling functions
	private Task ForwardFunctionCall(string type,DataInputBuff data,ServerConnection respondTo,int respondId,out int callId){
		var buff=new DataOutputBuff();
		buff.WriteByte((byte)PacketType.FunctionCall);
		callId=Interlocked.Increment(ref _nextId);
		buff.WriteLength(callId);
		buff.WriteString(type);
		buff.Write(data);


		_activeRequests.TryAdd(callId,(respondTo,respondId));

		return SendRaw(buff);
	}

	private async Task CallServer(string? type,Invoker invoker,DataInputBuff data,int callId){
		try{
			var method=data.ReadString();

			var args=RpcDataPrimitive.ReadArray(data);

			var tcs=new TaskCompletionSource<RpcDataPrimitive>();
			var context=new FunctionCallContext(
				type,
				method,
				args,
				sending=>{
					if(tcs.Task.IsCompleted) return;
					var msg=new DataOutputBuff();
					msg.WriteByte((byte)PacketType.MessageToCaller);
					msg.WriteLength(callId);
					var already=new Dictionary<RpcDataPrimitive,int>();
					msg.WriteArray(sending,d=>d.Write(msg,already));
					SendRaw(msg);
				},
				tcs,
				()=>Task.FromResult(PrettyName)
			);

			var serverCallId=Server.CallServer(context);
			_currentlyExecuting.TryAdd(callId,(null,serverCallId));

			try{
				var result=await Invoker.RunAndAwait(invoker.Invoke,context);
				tcs.TrySetResult(result);
				await Resolve(callId,result);
			} catch(Exception e){
				tcs.TrySetException(e);
				await Reject(callId,e);
			}
		} catch(Exception e){
			await Reject(callId,new RpcDataException($"Error reading binary stream ({nameof(CallServer)})",e));
		}
	}

	internal Action<int> CallFromServer(out int callId){
		callId=Interlocked.Increment(ref _nextId);
		var callIdCopy=callId;
		return serverCallId=>_activeRequests.TryAdd(callIdCopy,(null,serverCallId));
	}
	#endregion


	#region Local
	public readonly string Id;
	private string? _name;
	public string? Name{
		get=>_name;
		internal set{
			_name=value;
			Logger=Rpc.Logger.WithName("Env:"+Server.ServerName,"Con:"+PrettyName);
		}
	}
	public string PrettyName=>Name is{} name?$"{name} ({Id})":Id;


	public override string ToString(){
		var str=new StringBuilder(GetType().Name);
		str.Append('(').Append(GetHashCode().ToString("x8"));
		str.Append(':').Append(PrettyName);
		str.Append(')');
		return str.ToString();
	}

	internal void Register(string[] types,bool log){
		if(types.Length==0) return;
		List<string>? failed=null;
		lock(Types)
			foreach(var type in types)
				if(!Server.Register(type,this)) (failed??=[]).Add(type);
				else Types.Add(type);

		if(failed!=null){
			if(log)
				Logger.Warning(types.Length==1
					               ?$"Tried registering Type \"{types[0]}\""
					               :$"Tried registering Types \"{types.Join("\",\"")}\"");
			throw new RpcException(failed.Count==1
				                       ?$"Type \"{failed[0]}\" was already registered"
				                       :$"Types \"{failed.Join("\",\"")}\" were already registered");
		}
		if(log)
			Logger.Info(types.Length==1
				            ?$"Registered Type \"{types[0]}\""
				            :$"Registered Types \"{types.Join("\",\"")}\"");
	}

	internal void Unregister(string[] types,bool log){
		if(types.Length==0) return;
		List<string>? failed=null;

		lock(Types)
			foreach(var type in types)
				if(!Types.Remove(type)||!Server.Unregister(type,this))
					(failed??=[]).Add(type);

		if(failed!=null){
			if(log)
				Logger.Warning(types.Length==1
					               ?$"Tried unregistering Type \"{types[0]}\""
					               :$"Tried unregistering Types \"{types.Join("\",\"")}\"");
			throw new RpcException(failed.Count==1
				                       ?$"Type \"{failed[0]}\" was not registered"
				                       :$"Types \"{failed.Join("\",\"")}\" were not registered");
		}
		if(log)
			Logger.Info(types.Length==1
				            ?$"Unregistered Type \"{types[0]}\""
				            :$"Unregistered Types \"{types.Join("\",\"")}\"");
	}
	#endregion

	public string GetCaller(int callId)
		=>_activeRequests.TryGetValue(callId,out var tuple)
			  ?tuple.respondTo is{} respondTo?respondTo.PrettyName:Server.ServerName
			  :throw new RpcException("Error finding caller");

	internal void Statistics(Action<string,int> values,Action<ServerConnection?> referenced){
		values("connections",1);
		values("referenced",0);//for better sorting, will be filled out afterwards
		values("activeRequests",_activeRequests.Count);
		values("activeExecutions",_currentlyExecuting.Count);
		lock(Types) values("types",Types.Count);
		values("types_server",0);
		values("callId_"+PrettyName,_nextId);
		foreach(var (_,(con,_)) in _activeRequests) referenced(con);
		foreach(var (_,(con,_)) in _currentlyExecuting) referenced(con);
	}
}