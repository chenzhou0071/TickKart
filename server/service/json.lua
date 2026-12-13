-- 极简 JSON 编解码：vendor skynet 未带 cjson，控制面消息结构固定（扁平对象），够用即可。
-- encode：nil→null / boolean / number / string / table（整数键连续为数组，否则为对象）
-- decode：递归下降，支持 null/bool/number/string/array/object；null 解为 nil
local json = {}

local ESC = {
	['"'] = '\\"',
	['\\'] = '\\\\',
	['\b'] = '\\b',
	['\f'] = '\\f',
	['\n'] = '\\n',
	['\r'] = '\\r',
	['\t'] = '\\t',
}

local function encode_string(s)
	return '"' .. s:gsub('[%z\1-\31"\\]', function(c)
		return ESC[c] or string.format('\\u%04x', c:byte())
	end) .. '"'
end

local function is_array(t)
	local n = 0
	for k in pairs(t) do
		if type(k) ~= "number" then
			return false
		end
		n = n + 1
	end
	if n == 0 then
		return false -- 空表按对象编码（本工程对象都有 string 键）
	end
	for i = 1, n do
		if t[i] == nil then
			return false
		end
	end
	return true
end

function json.encode(v)
	local ty = type(v)
	if ty == "nil" then
		return "null"
	elseif ty == "boolean" then
		return tostring(v)
	elseif ty == "number" then
		return string.format("%.14g", v)
	elseif ty == "string" then
		return encode_string(v)
	elseif ty == "table" then
		if is_array(v) then
			local parts = {}
			for i = 1, #v do
				parts[i] = json.encode(v[i])
			end
			return "[" .. table.concat(parts, ",") .. "]"
		end
		local parts = {}
		for k, val in pairs(v) do
			if type(k) == "string" then
				parts[#parts + 1] = encode_string(k) .. ":" .. json.encode(val)
			end
		end
		return "{" .. table.concat(parts, ",") .. "}"
	end
	error("json.encode: unsupported type " .. ty)
end

local function decode_error(str, pos, msg)
	error(string.format("json.decode: %s at %d in %q", msg, pos, str), 0)
end

function json.decode(str)
	local pos = 1
	local len = #str

	local function skip_space()
		while pos <= len and str:find("^[ \t\r\n]", pos) do
			pos = pos + 1
		end
	end

	local parse_value

	local function parse_string()
		pos = pos + 1 -- 跳过开引号
		local parts = {}
		while true do
			local stop = str:find('["\\%z\1-\31]', pos)
			if not stop then
				decode_error(str, pos, "unterminated string")
			end
			parts[#parts + 1] = str:sub(pos, stop - 1)
			local c = str:sub(stop, stop)
			if c == '"' then
				pos = stop + 1
				return table.concat(parts)
			end
			local e = str:sub(stop + 1, stop + 1)
			local simple = { ['"'] = '"', ['\\'] = '\\', ['/'] = '/', b = '\b', f = '\f', n = '\n', r = '\r', t = '\t' }
			if simple[e] then
				parts[#parts + 1] = simple[e]
				pos = stop + 2
			elseif e == "u" then
				local code = tonumber(str:sub(stop + 2, stop + 5), 16)
				if not code then
					decode_error(str, stop, "bad \\u escape")
				end
				parts[#parts + 1] = utf8.char(code)
				pos = stop + 6
			else
				decode_error(str, stop, "bad escape")
			end
		end
	end

	local function parse_number()
		local s = pos
		pos = str:find("[^%-+0-9.eE]", pos) or (len + 1)
		local n = tonumber(str:sub(s, pos - 1))
		if not n then
			decode_error(str, s, "bad number")
		end
		return n
	end

	local function parse_array()
		pos = pos + 1 -- [
		local arr = {}
		skip_space()
		if str:sub(pos, pos) == "]" then
			pos = pos + 1
			return arr
		end
		while true do
			arr[#arr + 1] = parse_value()
			skip_space()
			local c = str:sub(pos, pos)
			if c == "]" then
				pos = pos + 1
				return arr
			end
			if c ~= "," then
				decode_error(str, pos, "expected , or ]")
			end
			pos = pos + 1
		end
	end

	local function parse_object()
		pos = pos + 1 -- {
		local obj = {}
		skip_space()
		if str:sub(pos, pos) == "}" then
			pos = pos + 1
			return obj
		end
		while true do
			skip_space()
			if str:sub(pos, pos) ~= '"' then
				decode_error(str, pos, "expected key string")
			end
			local key = parse_string()
			skip_space()
			if str:sub(pos, pos) ~= ":" then
				decode_error(str, pos, "expected :")
			end
			pos = pos + 1
			obj[key] = parse_value()
			skip_space()
			local c = str:sub(pos, pos)
			if c == "}" then
				pos = pos + 1
				return obj
			end
			if c ~= "," then
				decode_error(str, pos, "expected , or }")
			end
			pos = pos + 1
		end
	end

	parse_value = function()
		skip_space()
		local c = str:sub(pos, pos)
		if c == "" then
			decode_error(str, pos, "unexpected end")
		elseif c == '"' then
			return parse_string()
		elseif c == "{" then
			return parse_object()
		elseif c == "[" then
			return parse_array()
		elseif c == "t" and str:sub(pos, pos + 3) == "true" then
			pos = pos + 4
			return true
		elseif c == "f" and str:sub(pos, pos + 4) == "false" then
			pos = pos + 5
			return false
		elseif c == "n" and str:sub(pos, pos + 3) == "null" then
			pos = pos + 4
			return nil
		end
		return parse_number()
	end

	local v = parse_value()
	skip_space()
	if pos <= len then
		decode_error(str, pos, "trailing garbage")
	end
	return v
end

return json
