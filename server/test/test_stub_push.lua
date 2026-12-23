-- test_room_inputs 用 stub push 成员：不注册服务名，
-- 仅把收到的 push 消息转发给 owner，便于断言 broadcast（如 tuning_update）确实送达房内另一成员。
local skynet = require "skynet"
local owner = ...

skynet.start(function()
	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "push" then
			local msg = ...
			skynet.send(owner, "lua", "captured_push", skynet.self(), msg)
		end
	end)
	skynet.send(owner, "lua", "stub_ready", "push")
end)
