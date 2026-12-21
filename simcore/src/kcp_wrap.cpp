#include "simcore/kcp_wrap.h"

#include <stdlib.h>
#include <string.h>

#include "ikcp.h"

namespace {

const int kDefaultMtu = 480; /* 480 + 16B 协议包头 = 496 <= udp_rt MAX_PKT(512) */

struct KcpWrap {
    ikcpcb* kcp;
    char** outs; /* ikcp output 回调收集的待发 KCP 包（FIFO，[head, count) 有效） */
    int* olens;
    int head;
    int count;
    int cap;
};

int out_push(KcpWrap* w, const char* buf, int len) {
    if (len <= 0) return 0;
    if (w->head > 0 && w->head == w->count) {
        w->head = 0;
        w->count = 0;
    }
    if (w->count == w->cap) {
        int ncap = w->cap ? w->cap * 2 : 8;
        char** no = (char**)realloc(w->outs, sizeof(char*) * (size_t)ncap);
        if (!no) return -1;
        w->outs = no;
        int* nl = (int*)realloc(w->olens, sizeof(int) * (size_t)ncap);
        if (!nl) return -1;
        w->olens = nl;
        w->cap = ncap;
    }
    char* copy = (char*)malloc((size_t)len);
    if (!copy) return -1;
    memcpy(copy, buf, (size_t)len);
    w->outs[w->count] = copy;
    w->olens[w->count] = len;
    w->count++;
    return 0;
}

int kcp_output(const char* buf, int len, ikcpcb* kcp, void* user) {
    (void)kcp;
    return out_push((KcpWrap*)user, buf, len);
}

KcpWrap* as_wrap(void* h) {
    KcpWrap* w = (KcpWrap*)h;
    if (!w || !w->kcp) return NULL;
    return w;
}

}  // namespace

extern "C" void* tc_kcp_create(uint32_t conv) {
    KcpWrap* w = (KcpWrap*)calloc(1, sizeof(KcpWrap));
    if (!w) return NULL;
    w->kcp = ikcp_create((IUINT32)conv, w);
    if (!w->kcp) {
        free(w);
        return NULL;
    }
    ikcp_setoutput(w->kcp, kcp_output);
    if (ikcp_setmtu(w->kcp, kDefaultMtu) != 0) {
        ikcp_release(w->kcp);
        free(w);
        return NULL;
    }
    return w;
}

extern "C" void tc_kcp_destroy(void* h) {
    KcpWrap* w = (KcpWrap*)h;
    if (!w) return;
    if (w->kcp) {
        ikcp_release(w->kcp);
        w->kcp = NULL;
    }
    for (int i = w->head; i < w->count; ++i) free(w->outs[i]);
    free(w->outs);
    free(w->olens);
    free(w);
}

extern "C" void tc_kcp_nodelay(void* h, int nd, int iv, int rs, int nc) {
    KcpWrap* w = as_wrap(h);
    if (!w) return;
    ikcp_nodelay(w->kcp, nd, iv, rs, nc);
}

extern "C" void tc_kcp_wndsize(void* h, int snd, int rcv) {
    KcpWrap* w = as_wrap(h);
    if (!w) return;
    ikcp_wndsize(w->kcp, snd, rcv);
}

extern "C" void tc_kcp_setmtu(void* h, int mtu) {
    KcpWrap* w = as_wrap(h);
    if (!w) return;
    ikcp_setmtu(w->kcp, mtu);
}

extern "C" int tc_kcp_send(void* h, const void* data, int len) {
    KcpWrap* w = as_wrap(h);
    if (!w || len < 0) return -1;
    if (len == 0) return 0;
    if (!data) return -1;
    return ikcp_send(w->kcp, (const char*)data, len) < 0 ? -1 : 0;
}

extern "C" int tc_kcp_input(void* h, const void* data, int len) {
    KcpWrap* w = as_wrap(h);
    if (!w) return -1;
    if (len <= 0) return 0;
    if (!data) return -1;
    return ikcp_input(w->kcp, (const char*)data, (long)len);
}

extern "C" void tc_kcp_update(void* h, uint32_t now_ms) {
    KcpWrap* w = as_wrap(h);
    if (!w) return;
    ikcp_update(w->kcp, (IUINT32)now_ms);
    ikcp_flush(w->kcp);
}

extern "C" int tc_kcp_recv(void* h, void* out, int cap) {
    KcpWrap* w = as_wrap(h);
    if (!w) return 0;
    int sz = ikcp_peeksize(w->kcp);
    if (sz <= 0) return 0;
    if (!out || cap < sz) return -1;
    int n = ikcp_recv(w->kcp, (char*)out, cap);
    return n > 0 ? n : -1;
}

extern "C" int tc_kcp_take_output(void* h, void* out, int cap) {
    KcpWrap* w = as_wrap(h);
    if (!w || w->head >= w->count) return 0;
    int len = w->olens[w->head];
    if ((len > 0 && !out) || cap < len) return -1;
    if (len > 0) memcpy(out, w->outs[w->head], (size_t)len);
    free(w->outs[w->head]);
    w->outs[w->head] = NULL;
    w->head++;
    if (w->head == w->count) {
        w->head = 0;
        w->count = 0;
    }
    return len;
}

extern "C" int tc_kcp_wait_snd(void* h) {
    KcpWrap* w = as_wrap(h);
    if (!w) return 0;
    return ikcp_waitsnd(w->kcp);
}
