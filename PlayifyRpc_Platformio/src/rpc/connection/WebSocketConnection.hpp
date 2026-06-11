#include "WebSocketsClient.h"

namespace RpcInternal{
	namespace RpcConnection{

		enum PacketType{
			FunctionCall=0,
			FunctionSuccess=1,
			FunctionError=2,
			FunctionCancel=3,
			MessageToExecutor=4,
			MessageToCaller=5,
		};

		bool connected=false;
		bool webSocketInitialized=false;

		void onEvent(WStype_t type,uint8_t* payload,size_t length);

		void doConnect();

		void doDisconnect();

		String createUrl(String path);

		String _host;
		uint16_t _port;
		String _path;
		bool _disconnect;
		bool _wsConnected;
		
		struct ModdedWebSocket: WebSocketsClient{
			void setUrl(const String& url){
				_client.cUrl=url;
			}
			
			void loop2(){
				if (_port&&!clientIsConnected(&_client)//Same conditions as loop, except +100ms 
					&&(millis() - _lastConnectionFail +100) >= _reconnectInterval) {
					setUrl(createUrl(_path));
					_lastConnectionFail-=_reconnectInterval;//Ensure it is triggered now
				}
				
				loop();
			}
		}webSocket;

		void setup(const String& rpcToken,const String& host,uint16_t port,const String& path){
			webSocket.onEvent(onEvent);
			_host=host;
			_port=port;
			_path=path;
			webSocket.setExtraHeaders(("Cookie: RPC_TOKEN="+rpcToken).c_str());


			// start heartbeat (optional)
			// ping server every 15000 ms
			// expect pong from server within 3000 ms
			// consider connection disconnected if pong is not received 2 times
			webSocket.enableHeartbeat(15000,3000,2);
			
			webSocket.setReconnectInterval(5000);
		}

		void loop(){
			if (!webSocketInitialized) {
				webSocketInitialized=true;
				webSocket.begin(_host,_port,createUrl(_path));
			}
			
			if(_disconnect){
				_disconnect=false;
				webSocket.disconnect();
			}


			webSocket.loop2();
		}

		void receiveRpc(DataInput data);

		void onEvent(WStype_t type,uint8_t* payload,size_t length){
			switch(type){
				case WStype_DISCONNECTED:
					if(!WiFi.isConnected())Serial.println("[Rpc] Error connecting to RPC: Not yet connected to WiFi");
					else Serial.println("[Rpc] Reconnecting to RPC");
					
					webSocket.setUrl(createUrl(_path));
					
					_wsConnected=false;
					connected=false;
					doDisconnect();
					break;
				case WStype_CONNECTED:
					Serial.print("[Rpc] Connected to RPC (");
					Serial.print((char*)payload);
					Serial.println(")");
					
					_wsConnected=true;
					doConnect();
					break;
				case WStype_TEXT:
					Serial.print("[Rpc] WebSocket message: ");
					Serial.println((char*)payload);
					break;
				case WStype_BIN:
					receiveRpc(DataInput(payload,length,length));
					break;
				//continuation frames are not yet handled correctly
				default:
					break;
			}
		}

		void send(const DataOutput& data){
			webSocket.sendBIN(data.data(),data.size());
		}
	}
}