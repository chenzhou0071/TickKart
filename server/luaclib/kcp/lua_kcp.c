/* lua_kcp.c —— skynet C 模块：把 skywind3000/kcp (ikcp) 封装成 Lua userdata。
 * 设计：所有可能让 ikcp 产出 UDP 包的接口（input/send/update）都把产出包收集起来
 * 作为字符串多返回值返回（无产出返回 0 个值），由 Lua 侧逐包发往 udp_rt。
 * 这样避免在 ikcp 的 C 回调里重入 Lua（无需栈保护/lua_pcall），语义等价且更简单。
 * 接口：local kcp = require "lua_kcp"
 *   local k = kcp.create(conv)       -- userdata，__gc 自动 ikcp_release；默认 MTU 480
 *   k:input(data) -> pkt...          -- 喂入一包对端 KCP 数据，返回需回发的包
 *   k:send(bytes) -> pkt...          -- 上层入队一条消息
 *   k:update(now_ms) -> pkt...       -- 定时驱动（建议 10ms 一次）
 *   k:recv() -> msg | nil            -- 取一条完整有序消息
 *   k:setmtu(mtu) / k:nodelay(nd, iv, rs, nc) / k:wndsize(snd, rcv) / k:waitsnd() -> n
 */
#include <lua.h>
#include <lauxlib.h>
#include <stdlib.h>
#include <string.h>
#include "ikcp.h"

#define MT_NAME "TICKKART_KCP"
/* 480 + 16B 协议包头 = 496 ≤ udp_rt MAX_PKT(512)，保证 ch=1 整包不被长度上限丢弃 */
#define KCP_DEFAULT_MTU 480

typedef struct {
    ikcpcb* kcp;
    char** outs; /* ikcp output 回调收集的待发包 */
    int* olens;
    int on, ocap;
} lkcp_t;

static int out_push(lkcp_t* c, const char* buf, int len) {
    if (c->on == c->ocap) {
        int ncap = c->ocap ? c->ocap * 2 : 8;
        char** no = (char**)realloc(c->outs, sizeof(char*) * (size_t)ncap);
        if (!no) return -1;
        c->outs = no;
        int* nl = (int*)realloc(c->olens, sizeof(int) * (size_t)ncap);
        if (!nl) return -1;
        c->olens = nl;
        c->ocap = ncap;
    }
    char* copy = (char*)malloc(len > 0 ? (size_t)len : 1);
    if (!copy) return -1;
    if (len > 0) memcpy(copy, buf, (size_t)len);
    c->outs[c->on] = copy;
    c->olens[c->on] = len;
    c->on++;
    return 0;
}

static int kcp_output(const char* buf, int len, ikcpcb* kcp, void* user) {
    (void)kcp;
    return out_push((lkcp_t*)user, buf, len);
}

/* 把输出队列里的包逐个压栈返回并清空队列 */
static int drain(lua_State* L, lkcp_t* c) {
    int n = c->on;
    if (n > 0) luaL_checkstack(L, n, "lua_kcp: too many outputs");
    for (int i = 0; i < n; ++i) {
        lua_pushlstring(L, c->outs[i], (size_t)c->olens[i]);
        free(c->outs[i]);
    }
    c->on = 0;
    return n;
}

static lkcp_t* check_kcp(lua_State* L) {
    lkcp_t* c = (lkcp_t*)luaL_checkudata(L, 1, MT_NAME);
    if (!c->kcp) luaL_error(L, "lua_kcp: released object");
    return c;
}

static int l_create(lua_State* L) {
    lua_Unsigned conv = (lua_Unsigned)luaL_checkinteger(L, 1);
    lkcp_t* c = (lkcp_t*)lua_newuserdatauv(L, sizeof(lkcp_t), 0);
    memset(c, 0, sizeof(*c));
    luaL_setmetatable(L, MT_NAME);
    c->kcp = ikcp_create((IUINT32)conv, c);
    if (!c->kcp) return luaL_error(L, "ikcp_create failed");
    ikcp_setoutput(c->kcp, kcp_output);
    ikcp_setmtu(c->kcp, KCP_DEFAULT_MTU);
    return 1;
}

static int l_gc(lua_State* L) {
    lkcp_t* c = (lkcp_t*)luaL_checkudata(L, 1, MT_NAME);
    if (c->kcp) {
        ikcp_release(c->kcp);
        c->kcp = NULL;
    }
    for (int i = 0; i < c->on; ++i) free(c->outs[i]);
    free(c->outs);
    free(c->olens);
    c->outs = NULL;
    c->olens = NULL;
    c->on = c->ocap = 0;
    return 0;
}

static int l_input(lua_State* L) {
    lkcp_t* c = check_kcp(L);
    size_t len = 0;
    const char* data = luaL_checklstring(L, 2, &len);
    ikcp_input(c->kcp, data, (long)len); /* conv/长度不符返回 -1，直接忽略（不可靠链路常态） */
    return drain(L, c);
}

static int l_send(lua_State* L) {
    lkcp_t* c = check_kcp(L);
    size_t len = 0;
    const char* data = luaL_checklstring(L, 2, &len);
    if (len > 0 && ikcp_send(c->kcp, data, (int)len) < 0)
        return luaL_error(L, "ikcp_send failed (len=%d)", (int)len);
    return drain(L, c);
}

static int l_update(lua_State* L) {
    lkcp_t* c = check_kcp(L);
    lua_Integer now = luaL_checkinteger(L, 2);
    ikcp_update(c->kcp, (IUINT32)now);
    return drain(L, c);
}

static int l_recv(lua_State* L) {
    lkcp_t* c = check_kcp(L);
    int sz = ikcp_peeksize(c->kcp);
    if (sz <= 0) return 0; /* 无完整消息：Lua 侧拿到 nil */
    char* buf = (char*)malloc((size_t)sz);
    if (!buf) return luaL_error(L, "lua_kcp: out of memory");
    int n = ikcp_recv(c->kcp, buf, sz);
    if (n > 0) lua_pushlstring(L, buf, (size_t)n);
    free(buf);
    return n > 0 ? 1 : 0;
}

static int l_setmtu(lua_State* L) {
    lkcp_t* c = check_kcp(L);
    ikcp_setmtu(c->kcp, (int)luaL_checkinteger(L, 2));
    return 0;
}

static int l_nodelay(lua_State* L) {
    lkcp_t* c = check_kcp(L);
    ikcp_nodelay(c->kcp, (int)luaL_checkinteger(L, 2), (int)luaL_checkinteger(L, 3),
                 (int)luaL_checkinteger(L, 4), (int)luaL_checkinteger(L, 5));
    return 0;
}

static int l_wndsize(lua_State* L) {
    lkcp_t* c = check_kcp(L);
    ikcp_wndsize(c->kcp, (int)luaL_checkinteger(L, 2), (int)luaL_checkinteger(L, 3));
    return 0;
}

static int l_waitsnd(lua_State* L) {
    lkcp_t* c = check_kcp(L);
    lua_pushinteger(L, ikcp_waitsnd(c->kcp));
    return 1;
}

int luaopen_lua_kcp(lua_State* L) {
    luaL_newmetatable(L, MT_NAME);
    lua_pushcfunction(L, l_gc);
    lua_setfield(L, -2, "__gc");
    lua_newtable(L);
    static const luaL_Reg methods[] = {
        {"input", l_input},   {"send", l_send},       {"update", l_update},
        {"recv", l_recv},     {"setmtu", l_setmtu},   {"nodelay", l_nodelay},
        {"wndsize", l_wndsize}, {"waitsnd", l_waitsnd}, {NULL, NULL}};
    luaL_setfuncs(L, methods, 0);
    lua_setfield(L, -2, "__index");
    lua_pop(L, 1);

    lua_newtable(L);
    lua_pushcfunction(L, l_create);
    lua_setfield(L, -2, "create");
    lua_pushinteger(L, KCP_DEFAULT_MTU);
    lua_setfield(L, -2, "DEFAULT_MTU");
    return 1;
}
