#include <lua.h>
#include <lauxlib.h>
#include <string.h>
#include "simcore/sim.h"
#include "simcore/track.h"

#define STATE_SIZE ((int)sizeof(KartState))
#define INPUT_SIZE ((int)sizeof(KartInput))
#define TUNING_SIZE ((int)sizeof(Tuning))

/* core.sim_step(state_blob, input_blob, n, track_blob, tuning_blob, dt) -> state_blob
 * state_blob 为 n×55B（pack(1) KartState），input_blob 为 n×13B（KartInput），
 * track_blob 为 TKT1（TrackHeader 24B + TrackPoint×N 12B），tuning_blob 为 27×f32=108B。 */
static int l_sim_step(lua_State* L) {
    size_t slen, ilen, tlen, ulen;
    const char* s = luaL_checklstring(L, 1, &slen);
    const char* i = luaL_checklstring(L, 2, &ilen);
    int n = (int)luaL_checkinteger(L, 3);
    const char* trk = luaL_checklstring(L, 4, &tlen);
    const char* tun = luaL_checklstring(L, 5, &ulen);
    float dt = (float)luaL_checknumber(L, 6);
    if (n <= 0 || (int)slen != n * STATE_SIZE || (int)ilen != n * INPUT_SIZE)
        return luaL_error(L, "blob size mismatch: state=%d expect=%d input=%d expect=%d",
                          (int)slen, n * STATE_SIZE, (int)ilen, n * INPUT_SIZE);
    if (tlen < (size_t)TC_TRACK_HEADER_SIZE)
        return luaL_error(L, "track blob too short: %d", (int)tlen);
    if ((int)ulen != TUNING_SIZE)
        return luaL_error(L, "tuning blob size=%d expect=%d", (int)ulen, TUNING_SIZE);
    /* 拷到 userdata（可写且对齐）后在副本上模拟，再转回 string 返回 */
    char* out = (char*)lua_newuserdatauv(L, slen, 0);
    memcpy(out, s, slen);
    int rc = sim_step((KartState*)out, n, (const KartInput*)i,
                      (const uint8_t*)trk, (int)tlen, (const Tuning*)tun, dt);
    if (rc != 0)
        return luaL_error(L, "sim_step failed rc=%d", rc);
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
    lua_pushinteger(L, TUNING_SIZE);
    lua_setfield(L, -2, "TUNING_SIZE");
    lua_pushinteger(L, TC_TRACK_HEADER_SIZE);
    lua_setfield(L, -2, "TRACK_HEADER_SIZE");
    lua_pushinteger(L, TC_TRACK_POINT_SIZE);
    lua_setfield(L, -2, "TRACK_POINT_SIZE");
    return 1;
}
