package main

import "C"
import "unsafe"

func main() {}

//export AgoraPath
func AgoraPath(addr *C.char, port C.int) C.int {
	return C.int(pathOf(C.GoString(addr), int(port)))
}

//export AgoraDial
func AgoraDial(addr *C.char, port C.int, nonce *C.char) C.int {
	return C.int(openBridge(C.GoString(addr), int(port), C.GoBytes(unsafe.Pointer(nonce), 32)))
}

//export AgoraListen
func AgoraListen(state *C.char, port C.int, nonce *C.char, out *C.char) C.int {
	return C.int(listenBridge(C.GoString(state), int(port), C.GoBytes(unsafe.Pointer(nonce), 32), unsafe.Slice((*byte)(unsafe.Pointer(out)), 2048)))
}

//export AgoraStop
func AgoraStop(nonce *C.char) {
	stopBridge(C.GoBytes(unsafe.Pointer(nonce), 32))
}
