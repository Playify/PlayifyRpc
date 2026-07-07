using System.Net;
using System.Text;
using PlayifyRpc.Internal;
using PlayifyRpc.Internal.Data;
using PlayifyRpc.Server.Connections;
using PlayifyRpc.Types.Data.Objects;
using PlayifyUtility.HelperClasses;
using PlayifyUtility.Utils;
using PlayifyUtility.Utils.Extensions;
using PlayifyUtility.Web;
using PlayifyUtility.Web.Multipart;
using PlayifyUtility.Web.Utils;

namespace PlayifyRpc.Server;

public partial class RpcWebServer:WebBase{
	
	private static readonly Dictionary<string,RpcServer> RegisteredServers=new();
	private static string _rpcJs="rpc.js";
	
	public override bool HandleIllegalRequests=>false;

	public static async Task RunWebServer(IPEndPoint endPoint)=>await new RpcWebServer().RunHttp(endPoint);

	protected override async Task HandleRequest(WebSession session){
		//Handle token
		var rpcToken=session.Cookies.Get("RPC_TOKEN")??session.Args.Get("RPC_TOKEN")??"";
		if(!RegisteredServers.TryGetValue(rpcToken,out var rpcServer)
		   &&!RegisteredServers.TryGetValue("",out rpcServer)){//fallback to insecure
			await session.Send.Error(403);
			return;
		}

		//Handle Websocket
		if(session.WantsWebSocket(out var create)){
			await HandleWebSocket(rpcServer,session,create);
			return;
		}

		var rawUrl=session.RawUrl;
		if(rawUrl.EndsWith("/")) rawUrl=rawUrl.TrimEnd('/');

		if(rawUrl.StartsWith("/rpc/")||rawUrl=="/rpc"&&session.Type is RequestType.Post or RequestType.Put){
			var s=Uri.UnescapeDataString(rawUrl.Substring("/rpc".Length));
			await HandleWebCall(rpcServer,session,s);
			return;
		}


		switch(session.Path){
			case "/rpc.js":
				await session.Send.File(Path.ChangeExtension(_rpcJs,".js"));
				return;
			case "/rpc.js.map":
				await session.Send.File(Path.ChangeExtension(_rpcJs,".js.map"));
				return;
			case "/":
			case "/rpc":
			case "/rpc.html":
				await session.Send.File(Path.ChangeExtension(_rpcJs,".html"));
				return;
			case var _ when session.Type is RequestType.Post or RequestType.Put:
				await session.Send.Text("RPC_URL needs to end with /rpc e.g. ws://localhost:4590/rpc\r\n"+
				                        "Alternatively a reverse proxy should point to /rpc instead",404);
				return;
			default:
				await session.Send.Error(404);
				return;
		}
	}

	private enum ResponseType{
		Default,
		Void,
		File,
		Download,
		Http,
		Serve,
		Background,
	}

	private enum BodyType{
		Binary,
		String,
		Parse,
		Auto,
	}

	private static async Task<RpcDataPrimitive> FromBody<T>(MultipartRequest<T> session,BodyType type,ReferenceTo<Task<byte[]>?>? bodyRef) where T : class{
		var bytes=await (bodyRef?.Value??session.ReadByteArrayAsync());
		string? contentType;

		if(type==BodyType.Auto)
			if(session.Headers.TryGetValue("Content-Type",out contentType))
				if(contentType.StartsWith("application/x-www-form-urlencoded"))
					return RpcDataPrimitive.From(WebUtils.ParseQueryString(Encoding.UTF8.GetString(bytes)));
				else if(contentType.StartsWith("application/json")) type=BodyType.Parse;
				else if(contentType.StartsWith("application/xml")) type=BodyType.String;
				else if(contentType.StartsWith("application/octet-stream")) type=BodyType.Binary;
				else if(contentType.StartsWith("text/")) type=BodyType.String;
				else if(session.ReadMultipartAsync() is{} multipart)
					return RpcDataPrimitive.From(await multipart.SelectAsync(async part=>new StringMap{
						{"Filename",part.Filename},
						{"Name",part.Name},
						{"Content",await FromBody(part,BodyType.Auto,null)},
					}).ToList());
				else type=BodyType.Binary;
			else type=BodyType.Binary;


		if(type==BodyType.Binary) return RpcDataPrimitive.From(bytes);
		var str=Encoding.UTF8.GetString(bytes);
		if(type==BodyType.String) return RpcDataPrimitive.From(str);


		//Handle parsing of urlencoding extra
		if(type==BodyType.Parse&&session.Headers.TryGetValue("Content-Type",out contentType)
		                       &&contentType.StartsWith("application/x-www-form-urlencoded"))
			return RpcDataPrimitive.From(WebUtils.ParseQueryString(str));

		var parsed=RpcDataPrimitive.Parse(str)??throw new InvalidCastException("Error parsing body");
		if(type==BodyType.Parse) return parsed;
		throw new ArgumentOutOfRangeException(nameof(type),type,"Invalid body type");
	}


	internal static async Task HandleWebCall(RpcServer rpcServer,WebSession session,string s){

		var usedBody=false;
		var bodyRef=new ReferenceTo<Task<byte[]>?>();

		string? postArgs=null;
		Func<Task<string>>? postArgsProvider=session.Type is RequestType.Post or RequestType.Put
			                                     ?async ()=>{
				                                     if(postArgs!=null) return postArgs;
				                                     postArgs=Encoding.UTF8.GetString(await (bodyRef.Value??session.ReadByteArrayAsync()));
				                                     if(session.Headers.TryGetValue("Content-Type",out var contentType)
				                                        &&contentType.Contains("application/x-www-form-urlencoded"))
					                                     postArgs=RpcDataPrimitive.From(WebUtils.ParseQueryString(postArgs)).ToString();
				                                     return postArgs;
			                                     }
			                                     :null;

		var cancellationToken=CancellationToken.None;//TODO cancellationtoken


		(string? type,string? method,RpcDataPrimitive[] args)? callArgs=null;


		var prettyResponse=false;
		(ResponseType type,string? name) responseType=(ResponseType.Default,null);
		Exception? lastError=null;
		List<RpcDataPrimitive> appendArgs=[];
		RpcDataPrimitive? headersPrimitive=null;
		RpcDataPrimitive? cookiesPrimitive=null;
		RpcDataPrimitive? bodyBytesPrimitive=null;
		RpcDataPrimitive? bodyStringPrimitive=null;
		RpcDataPrimitive? bodyParsePrimitive=null;


		s="/"+s.TrimStart('/');
		for(var slashPos=s.Length;slashPos!=-1;slashPos=s.LastIndexOf('/',slashPos-1)){
			var expression=slashPos==0?"":s.Substring(1,slashPos-1);

			//Reset options to original values
			prettyResponse=false;
			usedBody=false;
			responseType=(ResponseType.Default,null);
			appendArgs.Clear();

			if(slashPos!=s.Length){
				var optionsSuccessful=true;
				foreach(var option in s.Substring(slashPos+1).Split('/'))
					if(option=="") FunctionUtils.Ignore(option);
					else if(option.Equals("void",StringComparison.OrdinalIgnoreCase)) responseType=(ResponseType.Void,null);
					else if(option.Equals("background",StringComparison.OrdinalIgnoreCase)) responseType=(ResponseType.Background,null);
					else if(option.Equals("pretty",StringComparison.OrdinalIgnoreCase)) prettyResponse=true;
					else if(option.Equals("headers",StringComparison.OrdinalIgnoreCase)) appendArgs.Add(headersPrimitive??=RpcDataPrimitive.From(session.Headers));
					else if(option.Equals("cookies",StringComparison.OrdinalIgnoreCase)) appendArgs.Add(cookiesPrimitive??=RpcDataPrimitive.From(session.Cookies));
					else if(option.Equals("body=binary",StringComparison.OrdinalIgnoreCase)) appendArgs.Add(bodyBytesPrimitive??=await Body(BodyType.Binary));
					else if(option.Equals("body=string",StringComparison.OrdinalIgnoreCase)) appendArgs.Add(bodyStringPrimitive??=await Body(BodyType.String));
					else if(option.Equals("body=json",StringComparison.OrdinalIgnoreCase)) appendArgs.Add(bodyParsePrimitive??=await Body(BodyType.Parse));
					else if(option.Equals("body=auto",StringComparison.OrdinalIgnoreCase)) appendArgs.Add(bodyParsePrimitive??=await Body(BodyType.Auto));
					else if(option.Equals("body",StringComparison.OrdinalIgnoreCase)) appendArgs.Add(bodyParsePrimitive??=await Body(BodyType.Auto));
					else if(option.Equals("http",StringComparison.OrdinalIgnoreCase)) responseType=(ResponseType.Http,null);
					else if(option.Equals("serve",StringComparison.OrdinalIgnoreCase)) responseType=(ResponseType.Serve,null);
					else if(option.TryRemoveFromStartOf("file=",out var rest,true)) responseType=(ResponseType.File,rest);
					else if(option.TryRemoveFromStartOf("download=",out rest,true)) responseType=(ResponseType.Download,rest);
					else if(option.TryRemoveFromStartOf("serve=",out rest,true)) responseType=(ResponseType.Serve,rest);
					else{
						optionsSuccessful=false;
						break;
					}
				if(!optionsSuccessful) break;


				Task<RpcDataPrimitive> Body(BodyType type){
					usedBody=true;
					return FromBody(session,type,bodyRef);
				}
			}


			try{
				callArgs=await Evaluate.Eval(expression,usedBody?null:postArgsProvider,true,appendArgs);
				break;
			} catch(Exception e){
				lastError=e;
			}
		}
		if(callArgs==null)
			if(lastError!=null){
				await session.Send
				             .Cache(false)
				             .Text(lastError.ToString(),500);
				return;
			} else callArgs=await Evaluate.Eval(s.TrimStart('/'),usedBody?null:postArgsProvider,true,appendArgs);

		RpcDataPrimitive result;
		try{
			var pendingCall=rpcServer.CallFunctionRaw(callArgs.Value.type,callArgs.Value.method,callArgs.Value.args);
			if(responseType.type==ResponseType.Background) result=RpcDataPrimitive.From(null);
			else result=await pendingCall;
		} catch(Exception e){
			await session.Send
			             .Cache(false)
			             .Text(e.ToString(),500);
			return;
		}

		switch(responseType.type){
			default:
			case ResponseType.Default:
				try{
					s=result.ToString(prettyResponse);
				} catch(Exception e){
					await session.Send
					             .Cache(false)
					             .Text(e.ToString(),500);
					return;
				}
				await session.Send
				             .Cache(false)
				             .Json(s);
				return;
			case ResponseType.Background:
			case ResponseType.Void:
				await session.Send.NoContent();
				return;
			case ResponseType.File:
			case ResponseType.Download:{
				session.Send
				       .Cache(false)
				       .Header("Content-Disposition",(responseType.type==ResponseType.Download?"attachment":"inline")
				                                     +$"; filename=\"{responseType.name?.Replace("\"","\\\"")}\";");

				if(!MimeMapping.TryGetValue(Path.GetExtension(responseType.name??""),out var mimeType)
				   &&!MimeMapping.TryGetValue(responseType.name??"",out mimeType)
				   &&!MimeMapping.TryGetValue("."+responseType.name,out mimeType)
				  ) mimeType="application/octet-stream";


				if(result.TryTo(out byte[]? bytes))
					await session.Send.Data(bytes!,mimeType);
				else if(result.IsString(out var str))
					await session.Send.Text(str,mimeType+"; charset=utf-8");
				else
					await session.Send.Text(result.ToString(prettyResponse),mimeType+"; charset=utf-8");
				return;
			}
			case ResponseType.Serve:{
				session.Send.Cache(false);

				if(result.IsNull()){
					await session.Send.NoContent();
				} else if(responseType.name!=null){
					if(!MimeMapping.TryGetValue(Path.GetExtension(responseType.name??""),out var mimeType)
					   &&!MimeMapping.TryGetValue(responseType.name??"",out mimeType)
					   &&!MimeMapping.TryGetValue("."+responseType.name,out mimeType)
					  ) mimeType="application/octet-stream";

					if(result.TryTo(out byte[]? bytes))
						await session.Send.Data(bytes!,mimeType);
					else if(result.IsString(out var str))
						await session.Send.Text(str,mimeType+"; charset=utf-8");
					else
						await session.Send.Text(result.ToString(prettyResponse),mimeType+"; charset=utf-8");
				} else{
					if(result.TryTo(out byte[]? bytes))
						await session.Send.Data(bytes!);
					else if(result.IsString(out var str))
						await session.Send.Text(str);
					else
						await session.Send.Text(result.ToString(prettyResponse));
				}
				return;
			}
			case ResponseType.Http:{
				session.Send.Cache(false);

				if(result.IsObject(out var entries)){
					var response=entries.ToDictionary();
					var status=response.TryGetValue("status",out var statusPrimitive)
						           ?statusPrimitive.TryTo(out int statusNumber)
							            ?statusNumber
							            :500
						           :200;

					if(response.TryGetValue("headers",out var responseHeaders))
						if(responseHeaders.IsObject(out var headersObject)){
							foreach(var (key,value) in headersObject)
								session.Send.Header(key,value.IsString(out var headerValue)?headerValue:value.ToString());
						} else if(responseHeaders.IsString(out var headersString)){
							foreach(var headerLine in headersString.Split('\r','\n'))
								if(headerLine.SliceAt(':') is{} tuple)//Check valid header
									session.Send.Header(tuple.left,tuple.right);
						} else if(responseHeaders.IsArray(out var headersArray)){
							foreach(var headerLinePrimitive in headersArray)
								if(headerLinePrimitive.IsString(out var headerLine)
								   &&headerLine.SliceAt(':') is{} tuple)//Check valid header
									session.Send.Header(tuple.left,tuple.right);
						}//else, invalid header => ignore


					if(!response.TryGetValue("body",out var responseBody))
						await session.Send.Data([],null,status);
					else if(responseBody.TryTo(out byte[]? bytes))
						await session.Send.Data(bytes!,null,status);
					else if(responseBody.IsString(out var str))
						await session.Send.Text(str,null,status);
					else
						await session.Send.Text(responseBody.ToString(prettyResponse),null,status);

				} else if(result.IsNull())
					await session.Send.NoContent();
				else if(result.TryTo(out byte[]? bytes))
					await session.Send.Data(bytes!,null);
				else if(result.IsString(out var str))
					await session.Send.Text(str,null);
				else
					await session.Send.Text(result.ToString(prettyResponse),null);
				return;
			}
		}
	}

	private static async Task HandleWebSocket(RpcServer rpcServer,WebSession session,Func<Task<WebSocket>> create){
		ServerConnectionWebSocket connection;
		try{
			connection=new ServerConnectionWebSocket(rpcServer,create,session.Args);
		} catch(Exception e){
			await session.Send
			             .Cache(false)
			             .Text(e.ToString(),500);
			return;
		}
		try{
			await connection.WebSocketTask;
		} catch(Exception){
			await connection.DisposeAsync();
			return;
		}
		try{

			string types;
			lock(connection.Types) types=connection.Types.Where(t=>t!="$"+connection.Id).Select(t=>$"\"{t}\"").Join(",");

			connection.Logger.Info(types==""
				                       ?"Connected (no Types)"
				                       :$"Connected (Types: {(types!=""?types:"<<none>>")})");

			await connection.ReceiveLoop();
		} finally{
			connection.Logger.Info("Disconnected");

			await connection.DisposeAsync();
		}
	}
}