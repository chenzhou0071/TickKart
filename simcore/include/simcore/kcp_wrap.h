#pragma once
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif
/*
 * kcp_wrap：把仓库内 server/luaclib/kcp/ikcp.c 封装成 C ABI，供 Windows simcore.dll
 * 自动导出、Unity Net/KcpChannel.cs P/Invoke 调用（仅编入 native_build DLL，
 * 不进 simcore 静态库，避免服务端 tickkart_core.so / lua_kcp.so 符号重复）。
 * 句柄 = ikcpcb* + 输出包 FIFO；所有返回 <0 的接口在失败时不消费队首/消息。
 */
void* tc_kcp_create(uint32_t conv); /* 默认 MTU 480；失败返回 NULL */
void  tc_kcp_destroy(void* h);      /* NULL 安全、幂等 */
void  tc_kcp_nodelay(void* h, int nd, int iv, int rs, int nc);
void  tc_kcp_wndsize(void* h, int snd, int rcv);
void  tc_kcp_setmtu(void* h, int mtu);
int   tc_kcp_send(void* h, const void* data, int len);   /* 0 成功 / <0 失败 */
int   tc_kcp_input(void* h, const void* data, int len);  /* 忽略返回值（不可靠链路常态） */
void  tc_kcp_update(void* h, uint32_t now_ms);           /* ikcp_update + ikcp_flush */
int   tc_kcp_recv(void* h, void* out, int cap);          /* >0 长度 / 0 无消息 / <0 缓冲不足（不消费） */
int   tc_kcp_take_output(void* h, void* out, int cap);   /* FIFO 取一条：>0 长度 / 0 取完 / <0 缓冲不足（保留队首） */
int   tc_kcp_wait_snd(void* h);
#ifdef __cplusplus
}
#endif
