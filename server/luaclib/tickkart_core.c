#include <lua.h>
#include <lauxlib.h>
#include <string.h>
#include "simcore/sim.h"
#include "simcore/track.h"
#include "simcore/items.h"

#define STATE_SIZE ((int)sizeof(KartState))
#define INPUT_SIZE ((int)sizeof(KartInput))
#define TUNING_SIZE ((int)sizeof(Tuning))
#define ITEM_BOX_SIZE ((int)sizeof(ItemBox))
#define ITEM_MISSILE_SIZE ((int)sizeof(ItemMissile))
#define ITEM_BANANA_SIZE ((int)sizeof(ItemBanana))
#define ITEMS_CONFIG_SIZE ((int)sizeof(ItemConfig))
#define MISSILE_WORLD_SIZE (TC_ITEM_MAX_MISSILES * ITEM_MISSILE_SIZE)
#define BANANA_WORLD_SIZE (TC_ITEM_MAX_BANANAS * ITEM_BANANA_SIZE)
#define MAX_KARTS 8

/* core.sim_step(state_blob, input_blob, n, track_blob, tuning_blob, dt) -> state_blob
 * state_blob 为 n×72B（pack(1) KartState），input_blob 为 n×13B（KartInput），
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

/* core.items_config_valid(cfg_blob) -> boolean */
static int l_items_config_valid(lua_State* L) {
    size_t clen;
    const char* cfg = luaL_checklstring(L, 1, &clen);
    if ((int)clen != ITEMS_CONFIG_SIZE)
        return luaL_error(L, "items_config_valid: cfg blob size=%d expect=%d",
                          (int)clen, ITEMS_CONFIG_SIZE);
    lua_pushboolean(L, tc_items_config_valid((const ItemConfig*)cfg) == 1);
    return 1;
}

/* core.items_boxes_step(boxes_blob, box_n, karts_blob, n, active_mask, cfg_blob, dt)
 *   -> new boxes_blob, picks_blob (<B count + count×<BB: kart, box 0 基) */
static int l_items_boxes_step(lua_State* L) {
    size_t blen, klen, clen;
    const char* b = luaL_checklstring(L, 1, &blen);
    lua_Integer box_n_i = luaL_checkinteger(L, 2);
    const char* k = luaL_checklstring(L, 3, &klen);
    lua_Integer n_i = luaL_checkinteger(L, 4);
    lua_Integer mask_i = luaL_checkinteger(L, 5);
    const char* cfg = luaL_checklstring(L, 6, &clen);
    float dt = (float)luaL_checknumber(L, 7);
    if (box_n_i < 0 || box_n_i > TC_ITEM_MAX_BOXES)
        return luaL_error(L, "items_boxes_step: box_n out of range: %d", (int)box_n_i);
    int box_n = (int)box_n_i;
    if ((int)blen != box_n * ITEM_BOX_SIZE)
        return luaL_error(L, "items_boxes_step: boxes blob size=%d expect=%d",
                          (int)blen, box_n * ITEM_BOX_SIZE);
    if (n_i < 0 || n_i > MAX_KARTS)
        return luaL_error(L, "items_boxes_step: n out of range: %d", (int)n_i);
    int n = (int)n_i;
    if ((int)klen != n * STATE_SIZE)
        return luaL_error(L, "items_boxes_step: karts blob size=%d expect=%d (n=%d)",
                          (int)klen, n * STATE_SIZE, n);
    if (mask_i < 0 || mask_i > 255)
        return luaL_error(L, "items_boxes_step: active_mask out of range: %d", (int)mask_i);
    if ((int)clen != ITEMS_CONFIG_SIZE)
        return luaL_error(L, "items_boxes_step: cfg blob size=%d expect=%d",
                          (int)clen, ITEMS_CONFIG_SIZE);

    size_t alloc = box_n > 0 ? blen : 1;
    char* boxes = (char*)lua_newuserdatauv(L, alloc, 0);
    memcpy(boxes, b, blen);
    ItemPick picks[TC_ITEM_MAX_BOXES];
    int pick_n = 0;
    int rc = tc_items_boxes_step((ItemBox*)boxes, box_n, (const KartState*)k, n,
                                 (uint8_t)mask_i, (const ItemConfig*)cfg, dt,
                                 picks, TC_ITEM_MAX_BOXES, &pick_n);
    if (rc != 0)
        return luaL_error(L, "items_boxes_step failed rc=%d", rc);
    lua_pushlstring(L, boxes, blen);
    lua_remove(L, -2); /* 去掉可写 userdata 副本，仅返回新 string */

    char out[1 + TC_ITEM_MAX_BOXES * 2];
    out[0] = (char)pick_n;
    for (int i = 0; i < pick_n; ++i) {
        out[1 + i * 2] = (char)picks[i].kart;
        out[1 + i * 2 + 1] = (char)picks[i].box;
    }
    lua_pushlstring(L, out, (size_t)(1 + pick_n * 2));
    return 2;
}

/* core.items_fire_missile(missiles_blob, id, owner, karts_blob, n, active_mask, cfg_blob)
 *   -> new missiles_blob（失败时原样返回）, ok boolean */
static int l_items_fire_missile(lua_State* L) {
    size_t mlen, klen, clen;
    const char* m = luaL_checklstring(L, 1, &mlen);
    lua_Integer id_i = luaL_checkinteger(L, 2);
    lua_Integer owner_i = luaL_checkinteger(L, 3);
    const char* k = luaL_checklstring(L, 4, &klen);
    lua_Integer n_i = luaL_checkinteger(L, 5);
    lua_Integer mask_i = luaL_checkinteger(L, 6);
    const char* cfg = luaL_checklstring(L, 7, &clen);
    if (mlen % ITEM_MISSILE_SIZE != 0)
        return luaL_error(L, "items_fire_missile: missiles blob size=%d must be 1..%d slots of %d",
                          (int)mlen, TC_ITEM_MAX_MISSILES, ITEM_MISSILE_SIZE);
    int cap = (int)(mlen / ITEM_MISSILE_SIZE);
    if (cap < 1 || cap > TC_ITEM_MAX_MISSILES)
        return luaL_error(L, "items_fire_missile: missiles blob size=%d must be 1..%d slots of %d",
                          (int)mlen, TC_ITEM_MAX_MISSILES, ITEM_MISSILE_SIZE);
    if (id_i < 0 || id_i > 255)
        return luaL_error(L, "items_fire_missile: id out of range: %d", (int)id_i);
    if (owner_i < 0 || owner_i > 255)
        return luaL_error(L, "items_fire_missile: owner out of range: %d", (int)owner_i);
    if (n_i < 0 || n_i > MAX_KARTS)
        return luaL_error(L, "items_fire_missile: n out of range: %d", (int)n_i);
    int n = (int)n_i;
    if ((int)klen != n * STATE_SIZE)
        return luaL_error(L, "items_fire_missile: karts blob size=%d expect=%d (n=%d)",
                          (int)klen, n * STATE_SIZE, n);
    if (mask_i < 0 || mask_i > 255)
        return luaL_error(L, "items_fire_missile: active_mask out of range: %d", (int)mask_i);
    if ((int)clen != ITEMS_CONFIG_SIZE)
        return luaL_error(L, "items_fire_missile: cfg blob size=%d expect=%d",
                          (int)clen, ITEMS_CONFIG_SIZE);

    char* missiles = (char*)lua_newuserdatauv(L, mlen, 0);
    memcpy(missiles, m, mlen);
    int rc = tc_items_fire_missile((ItemMissile*)missiles, cap, (uint8_t)id_i, (uint8_t)owner_i,
                                   (const KartState*)k, n, (uint8_t)mask_i, (const ItemConfig*)cfg);
    if (rc < 0)
        return luaL_error(L, "items_fire_missile failed rc=%d", rc);
    lua_pushlstring(L, missiles, mlen);
    lua_remove(L, -2);
    lua_pushboolean(L, rc == 1);
    return 2;
}

/* core.items_drop_banana(bananas_blob, id, owner, karts_blob, n, cfg_blob)
 *   -> new bananas_blob */
static int l_items_drop_banana(lua_State* L) {
    size_t blen, klen, clen;
    const char* b = luaL_checklstring(L, 1, &blen);
    lua_Integer id_i = luaL_checkinteger(L, 2);
    lua_Integer owner_i = luaL_checkinteger(L, 3);
    const char* k = luaL_checklstring(L, 4, &klen);
    lua_Integer n_i = luaL_checkinteger(L, 5);
    const char* cfg = luaL_checklstring(L, 6, &clen);
    if (blen % ITEM_BANANA_SIZE != 0)
        return luaL_error(L, "items_drop_banana: bananas blob size=%d must be 1..%d slots of %d",
                          (int)blen, TC_ITEM_MAX_BANANAS, ITEM_BANANA_SIZE);
    int cap = (int)(blen / ITEM_BANANA_SIZE);
    if (cap < 1 || cap > TC_ITEM_MAX_BANANAS)
        return luaL_error(L, "items_drop_banana: bananas blob size=%d must be 1..%d slots of %d",
                          (int)blen, TC_ITEM_MAX_BANANAS, ITEM_BANANA_SIZE);
    if (id_i < 0 || id_i > 255)
        return luaL_error(L, "items_drop_banana: id out of range: %d", (int)id_i);
    if (owner_i < 0 || owner_i > 255)
        return luaL_error(L, "items_drop_banana: owner out of range: %d", (int)owner_i);
    if (n_i < 0 || n_i > MAX_KARTS)
        return luaL_error(L, "items_drop_banana: n out of range: %d", (int)n_i);
    int n = (int)n_i;
    if ((int)klen != n * STATE_SIZE)
        return luaL_error(L, "items_drop_banana: karts blob size=%d expect=%d (n=%d)",
                          (int)klen, n * STATE_SIZE, n);
    if ((int)clen != ITEMS_CONFIG_SIZE)
        return luaL_error(L, "items_drop_banana: cfg blob size=%d expect=%d",
                          (int)clen, ITEMS_CONFIG_SIZE);

    char* bananas = (char*)lua_newuserdatauv(L, blen, 0);
    memcpy(bananas, b, blen);
    int rc = tc_items_drop_banana((ItemBanana*)bananas, cap, (uint8_t)id_i, (uint8_t)owner_i,
                                  (const KartState*)k, n, (const ItemConfig*)cfg);
    if (rc < 0)
        return luaL_error(L, "items_drop_banana failed rc=%d", rc);
    lua_pushlstring(L, bananas, blen);
    lua_remove(L, -2);
    return 1;
}

/* core.items_advance(missiles_blob, bananas_blob, karts_blob, n, active_mask, cfg_blob, dt)
 *   -> new missiles_blob, new bananas_blob, new karts_blob,
 *      hits_blob (<B count + count×<BBBB: source, attacker, target, entity_id) */
static int l_items_advance(lua_State* L) {
    size_t mlen, blen, klen, clen;
    const char* m = luaL_checklstring(L, 1, &mlen);
    const char* b = luaL_checklstring(L, 2, &blen);
    const char* k = luaL_checklstring(L, 3, &klen);
    lua_Integer n_i = luaL_checkinteger(L, 4);
    lua_Integer mask_i = luaL_checkinteger(L, 5);
    const char* cfg = luaL_checklstring(L, 6, &clen);
    float dt = (float)luaL_checknumber(L, 7);
    if (mlen % ITEM_MISSILE_SIZE != 0)
        return luaL_error(L, "items_advance: missiles blob size=%d must be 1..%d slots of %d",
                          (int)mlen, TC_ITEM_MAX_MISSILES, ITEM_MISSILE_SIZE);
    int mcap = (int)(mlen / ITEM_MISSILE_SIZE);
    if (mcap < 1 || mcap > TC_ITEM_MAX_MISSILES)
        return luaL_error(L, "items_advance: missiles blob size=%d must be 1..%d slots of %d",
                          (int)mlen, TC_ITEM_MAX_MISSILES, ITEM_MISSILE_SIZE);
    if (blen % ITEM_BANANA_SIZE != 0)
        return luaL_error(L, "items_advance: bananas blob size=%d must be 1..%d slots of %d",
                          (int)blen, TC_ITEM_MAX_BANANAS, ITEM_BANANA_SIZE);
    int bcap = (int)(blen / ITEM_BANANA_SIZE);
    if (bcap < 1 || bcap > TC_ITEM_MAX_BANANAS)
        return luaL_error(L, "items_advance: bananas blob size=%d must be 1..%d slots of %d",
                          (int)blen, TC_ITEM_MAX_BANANAS, ITEM_BANANA_SIZE);
    if (n_i < 0 || n_i > MAX_KARTS)
        return luaL_error(L, "items_advance: n out of range: %d", (int)n_i);
    int n = (int)n_i;
    if ((int)klen != n * STATE_SIZE)
        return luaL_error(L, "items_advance: karts blob size=%d expect=%d (n=%d)",
                          (int)klen, n * STATE_SIZE, n);
    if (mask_i < 0 || mask_i > 255)
        return luaL_error(L, "items_advance: active_mask out of range: %d", (int)mask_i);
    if ((int)clen != ITEMS_CONFIG_SIZE)
        return luaL_error(L, "items_advance: cfg blob size=%d expect=%d",
                          (int)clen, ITEMS_CONFIG_SIZE);

    char* missiles = (char*)lua_newuserdatauv(L, mlen, 0);
    memcpy(missiles, m, mlen);
    char* bananas = (char*)lua_newuserdatauv(L, blen, 0);
    memcpy(bananas, b, blen);
    size_t kalloc = klen > 0 ? klen : 1;
    char* karts = (char*)lua_newuserdatauv(L, kalloc, 0);
    memcpy(karts, k, klen);
    ItemHit hits[TC_ITEM_MAX_MISSILES + TC_ITEM_MAX_BANANAS];
    int hit_n = 0;
    int rc = tc_items_advance((ItemMissile*)missiles, mcap, (ItemBanana*)bananas, bcap,
                              (KartState*)karts, n, (uint8_t)mask_i, (const ItemConfig*)cfg, dt,
                              hits, TC_ITEM_MAX_MISSILES + TC_ITEM_MAX_BANANAS, &hit_n);
    if (rc != 0)
        return luaL_error(L, "items_advance failed rc=%d", rc);
    lua_pushlstring(L, missiles, mlen);
    lua_pushlstring(L, bananas, blen);
    lua_pushlstring(L, karts, klen);
    lua_remove(L, -4); /* 去掉 karts userdata */
    lua_remove(L, -4); /* 去掉 bananas userdata */
    lua_remove(L, -4); /* 去掉 missiles userdata */

    char out[1 + (TC_ITEM_MAX_MISSILES + TC_ITEM_MAX_BANANAS) * 4];
    out[0] = (char)hit_n;
    for (int i = 0; i < hit_n; ++i) {
        out[1 + i * 4 + 0] = (char)hits[i].source;
        out[1 + i * 4 + 1] = (char)hits[i].attacker;
        out[1 + i * 4 + 2] = (char)hits[i].target;
        out[1 + i * 4 + 3] = (char)hits[i].entity_id;
    }
    lua_pushlstring(L, out, (size_t)(1 + hit_n * 4));
    return 4;
}

static void set_int(lua_State* L, const char* name, int v) {
    lua_pushinteger(L, v);
    lua_setfield(L, -2, name);
}

int luaopen_tickkart_core(lua_State* L) {
    luaL_Reg api[] = {
        {"sim_step", l_sim_step},
        {"items_config_valid", l_items_config_valid},
        {"items_boxes_step", l_items_boxes_step},
        {"items_fire_missile", l_items_fire_missile},
        {"items_drop_banana", l_items_drop_banana},
        {"items_advance", l_items_advance},
        {NULL, NULL},
    };
    luaL_newlib(L, api);
    set_int(L, "STATE_SIZE", STATE_SIZE);
    set_int(L, "INPUT_SIZE", INPUT_SIZE);
    set_int(L, "TUNING_SIZE", TUNING_SIZE);
    set_int(L, "TRACK_HEADER_SIZE", TC_TRACK_HEADER_SIZE);
    set_int(L, "TRACK_POINT_SIZE", TC_TRACK_POINT_SIZE);
    set_int(L, "ITEM_NONE", TC_ITEM_NONE);
    set_int(L, "ITEM_BOOST", TC_ITEM_BOOST);
    set_int(L, "ITEM_MISSILE", TC_ITEM_MISSILE);
    set_int(L, "ITEM_BANANA", TC_ITEM_BANANA);
    set_int(L, "ITEM_MAX_BOXES", TC_ITEM_MAX_BOXES);
    set_int(L, "ITEM_MAX_MISSILES", TC_ITEM_MAX_MISSILES);
    set_int(L, "ITEM_MAX_BANANAS", TC_ITEM_MAX_BANANAS);
    set_int(L, "ITEM_BOX_SIZE", ITEM_BOX_SIZE);
    set_int(L, "ITEM_MISSILE_SIZE", ITEM_MISSILE_SIZE);
    set_int(L, "ITEM_BANANA_SIZE", ITEM_BANANA_SIZE);
    set_int(L, "ITEMS_CONFIG_SIZE", ITEMS_CONFIG_SIZE);
    set_int(L, "MISSILE_WORLD_SIZE", MISSILE_WORLD_SIZE);
    set_int(L, "BANANA_WORLD_SIZE", BANANA_WORLD_SIZE);
    set_int(L, "FLAG_SPIN", TC_FLAG_SPIN);
    set_int(L, "FLAG_SLOW", TC_FLAG_SLOW);
    set_int(L, "FLAG_STUN", TC_FLAG_STUN);
    return 1;
}
