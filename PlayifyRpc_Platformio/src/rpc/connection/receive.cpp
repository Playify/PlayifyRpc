#include "Arduino.h"

namespace RpcInternal{
#define MACRO_STR2(x) #x
#define MACRO_STR(x) MACRO_STR2(x)
	const char* getRpcVersion(){
		return MACRO_STR(RPC_LIB_VERSION C++);
	}
#undef MACRO_STR
#undef MACRO_STR2
}