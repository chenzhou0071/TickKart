local skynet = require "skynet"

skynet.start(function()
	math.randomseed(os.time()) -- token 随机源
	skynet.error("TICKKART_BOOT_OK")
	skynet.newservice("test_bootstrap")
	skynet.newservice("hotfix")
	skynet.newservice("room_mgr")
	skynet.newservice("replay")
	skynet.newservice("kcp_rt")
	skynet.newservice("udp_rt")
	skynet.newservice("tcp_gate")
end)
