local skynet = require "skynet"

skynet.start(function()
	skynet.error("TICKKART_BOOT_OK")
	skynet.newservice("test_bootstrap")
end)
