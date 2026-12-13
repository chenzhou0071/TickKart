#include <lua.h>
#include <lauxlib.h>
#include <string.h>
#include "simcore/sim.h"

#define STATE_SIZE ((int)sizeof(KartState))
#define INPUT_SIZE ((int)sizeof(KartInput))

/* core.sim_step(state_blob, input_blob, n, half_x, half_z, dt) -> state_blob
 * state_blob 为 n×25B（pack(1) 的 KartState 布局），input_blob 为 n×13B（KartInput）。 */
static int l_sim_step(lua_State* L) {
    size_t slen, ilen;
    const char* s = luaL_checklstring(L, 1, &slen);
    const char* i = luaL_checklstring(L, 2, &ilen);
    int n = (int)luaL_checkinteger(L, 3);
    float half[2] = {(float)luaL_checknumber(L, 4), (float)luaL_checknumber(L, 5)};
    float dt = (float)luaL_checknumber(L, 6);
    if (n <= 0 || (int)slen != n * STATE_SIZE || (int)ilen != n * INPUT_SIZE)
        return luaL_error(L, "blob size mismatch: state=%d expect=%d input=%d expect=%d",
                          (int)slen, n * STATE_SIZE, (int)ilen, n * INPUT_SIZE);
    /* 拷到 userdata（可写且对齐）后在副本上模拟，再转回 string 返回 */
    char* out = (char*)lua_newuserdatauv(L, slen, 0);
    memcpy(out, s, slen);
    sim_step((KartState*)out, n, (const KartInput*)i, half, dt);
    lua_pushlstring(L, out, slen);
    return 1;
}

int luaopen_tickkart_core(lua_State* L) {
    luaL_Reg api[] = {{"sim_step", l_sim_step}, {NULL, NULL}};
    luaL_newlib(L, api);
    lua_pushinteger(L, STATE_SIZE);
    lua_setfield(L, -2, "STATE_SIZE");
    lua_pushinteger(L, INPUT_SIZE);
    lua_setfield(L, -2, "INPUT_SIZE");
    return 1;
}
