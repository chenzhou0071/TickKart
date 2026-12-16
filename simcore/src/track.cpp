#include "simcore/track.h"

#include <cmath>
#include <cstring>

static const TrackHeader* tc_hdr(const uint8_t* blob) {
    return reinterpret_cast<const TrackHeader*>(blob);
}
static const TrackPoint* tc_pts(const uint8_t* blob) {
    return reinterpret_cast<const TrackPoint*>(blob + TC_TRACK_HEADER_SIZE);
}

static void tc_seg_tangent(const TrackPoint* a, const TrackPoint* b, float* tx, float* tz) {
    float dx = b->x - a->x, dz = b->z - a->z;
    float l = std::sqrt(dx * dx + dz * dz);
    if (l > 1e-12f) {
        *tx = dx / l;
        *tz = dz / l;
    } else {
        *tx = 0.f;
        *tz = 1.f;
    }
}

static void tc_point_on_seg(const TrackPoint* a, const TrackPoint* b, float x, float z,
                            float* t_out, float* d2_out, float* qx_out, float* qz_out) {
    float bx = b->x - a->x, bz = b->z - a->z;
    float len2 = bx * bx + bz * bz;
    float t = len2 > 1e-12f ? ((x - a->x) * bx + (z - a->z) * bz) / len2 : 0.f;
    if (t < 0.f) t = 0.f;
    else if (t > 1.f) t = 1.f;
    float qx = a->x + bx * t, qz = a->z + bz * t;
    float dx = x - qx, dz = z - qz;
    *t_out = t;
    *d2_out = dx * dx + dz * dz;
    *qx_out = qx;
    *qz_out = qz;
}

int tc_track_validate(const uint8_t* blob, int len) {
    if (!blob || len < TC_TRACK_HEADER_SIZE) return -1;
    TrackHeader h;
    std::memcpy(&h, blob, TC_TRACK_HEADER_SIZE);
    if (h.magic != TC_TRACK_MAGIC || h.version != TC_TRACK_VERSION || h.reserved != 0) return -2;
    if (h.checkpoint_count != TC_TRACK_CHECKPOINTS) return -2;
    if (!std::isfinite(h.length) || !std::isfinite(h.road_width) || !(h.length > 0.f) || !(h.road_width > 0.f)) return -2;
    if (h.point_count < TC_TRACK_MIN_POINTS) return -3;
    long long need = (long long)TC_TRACK_HEADER_SIZE + (long long)h.point_count * TC_TRACK_POINT_SIZE;
    if ((long long)len != need) return -3;

    const TrackPoint* pts = tc_pts(blob);
    for (uint32_t i = 0; i < h.point_count; ++i) {
        if (!std::isfinite(pts[i].x) || !std::isfinite(pts[i].z) || !std::isfinite(pts[i].s)) return -4;
        if (i == 0) {
            if (pts[i].s != 0.f) return -4;
        } else if (!(pts[i].s > pts[i - 1].s)) {
            return -4;
        }
    }
    if (!(pts[h.point_count - 1].s < h.length)) return -4;

    // 闭合误差（先于段长检查，便于区分 -6 / -5）
    const TrackPoint* last = &pts[h.point_count - 1];
    const TrackPoint* first = &pts[0];
    float cdx = first->x - last->x, cdz = first->z - last->z;
    float closing = std::sqrt(cdx * cdx + cdz * cdz);
    float closure = last->s + closing - h.length;
    if (std::fabs(closure) >= 0.1f) return -6;

    for (uint32_t i = 0; i < h.point_count; ++i) {
        const TrackPoint* a = &pts[i];
        const TrackPoint* b = &pts[(i + 1) % h.point_count];
        float ds = (i + 1 < h.point_count) ? (b->s - a->s) : (h.length - a->s);
        float dx = b->x - a->x, dz = b->z - a->z;
        float dist = std::sqrt(dx * dx + dz * dz);
        if (!(dist >= 0.45f && dist <= 0.55f)) return -5;
        if (std::fabs(dist - ds) >= 0.002f) return -5;
    }
    return 0;
}

int tc_track_tangent(const uint8_t* blob, int len, int seg, float* tx, float* tz) {
    if (!blob || !tx || !tz || len < TC_TRACK_HEADER_SIZE) return -1;
    const TrackHeader* h = tc_hdr(blob);
    int n = (int)h->point_count;
    if (h->magic != TC_TRACK_MAGIC || n < 2 || seg < 0 || seg >= n) return -2;
    if (len < TC_TRACK_HEADER_SIZE + n * TC_TRACK_POINT_SIZE) return -3;
    const TrackPoint* pts = tc_pts(blob);
    tc_seg_tangent(&pts[seg], &pts[(seg + 1) % n], tx, tz);
    return 0;
}

static tc_projection tc_project_scan(const uint8_t* blob, float x, float z, int hint, bool full) {
    const TrackHeader* h = tc_hdr(blob);
    const TrackPoint* pts = tc_pts(blob);
    const int n = (int)h->point_count;
    int best_seg = -1;
    float best_d2 = 0.f, best_t = 0.f, best_qx = 0.f, best_qz = 0.f;
    const int count = full ? n : 17;
    for (int k = 0; k < count; ++k) {
        int seg = full ? k : ((hint - 8 + k) % n + n) % n;
        const TrackPoint* a = &pts[seg];
        const TrackPoint* b = &pts[(seg + 1) % n];
        float t, d2, qx, qz;
        tc_point_on_seg(a, b, x, z, &t, &d2, &qx, &qz);
        if (best_seg < 0 || d2 < best_d2) {  // 严格小于：等距保留靠前段
            best_seg = seg;
            best_d2 = d2;
            best_t = t;
            best_qx = qx;
            best_qz = qz;
        }
    }
    tc_projection out;
    const TrackPoint* a = &pts[best_seg];
    const TrackPoint* b = &pts[(best_seg + 1) % n];
    float tx, tz;
    tc_seg_tangent(a, b, &tx, &tz);
    float seg_len = (best_seg + 1 < n) ? (b->s - a->s) : (h->length - a->s);
    float s_m = a->s + best_t * seg_len;
    float s = h->length > 0.f ? s_m / h->length : 0.f;
    if (s < 0.f) s = 0.f;
    if (s >= 1.f) s = 0.f;
    out.seg = best_seg;
    out.s = s;
    out.lateral = (x - best_qx) * tz - (z - best_qz) * tx;  // 左负右正
    out.cx = best_qx;
    out.cz = best_qz;
    return out;
}

tc_projection tc_track_project(const uint8_t* blob, int len, float x, float z, int hint_seg) {
    tc_projection bad;
    bad.seg = -1;
    bad.s = 0.f;
    bad.lateral = 0.f;
    bad.cx = 0.f;
    bad.cz = 0.f;
    if (!blob || len < TC_TRACK_HEADER_SIZE) return bad;
    const TrackHeader* h = tc_hdr(blob);
    int n = (int)h->point_count;
    if (h->magic != TC_TRACK_MAGIC || n < 2 || len < TC_TRACK_HEADER_SIZE + n * TC_TRACK_POINT_SIZE) return bad;
    bool full = (hint_seg < 0 || hint_seg == TC_TRACK_NO_SEG || hint_seg >= n);
    tc_projection p = tc_project_scan(blob, x, z, full ? 0 : hint_seg, full);
    if (!full) {
        float dx = x - p.cx, dz = z - p.cz;
        float d = std::sqrt(dx * dx + dz * dz);
        if (d > 2.f * h->road_width) {
            p = tc_project_scan(blob, x, z, 0, true);
        }
    }
    return p;
}

int tc_track_advance(const uint8_t* blob, int len, float dt, float max_speed, float boost_factor,
                     float prev_x, float prev_z, float new_x, float new_z,
                     float prev_s, int prev_seg, uint8_t prev_next_cp, uint8_t prev_laps,
                     tc_track_step* out) {
    if (!out) return -1;
    int err = tc_track_validate(blob, len);
    if (err != 0) return err;
    const TrackHeader* h = tc_hdr(blob);
    const int n = (int)h->point_count;
    const float length = h->length;

    tc_track_step st;
    std::memset(&st, 0, sizeof(st));
    bool has_prev = (prev_seg >= 0 && prev_seg < n);
    tc_projection p = tc_track_project(blob, len, new_x, new_z, has_prev ? prev_seg : TC_TRACK_NO_SEG);

    if (!has_prev) {
        st.teleported = 0;
        st.lap_completed = 0;
        st.s = p.s;
        st.seg = p.seg;
        st.x = new_x;
        st.z = new_z;
        st.next_cp = prev_next_cp;
        st.laps_done = prev_laps;
        *out = st;
        return 0;
    }

    float s_old = prev_s;
    if (!(s_old >= 0.f) || s_old >= 1.f) s_old = 0.f;
    float ds = p.s - s_old;
    if (ds > 0.5f) ds -= 1.f;
    else if (ds < -0.5f) ds += 1.f;

    float max_step_m = max_speed * boost_factor * dt * 1.5f;
    if (std::fabs(ds) * length > max_step_m) {
        st.teleported = 1;
        st.lap_completed = 0;
        st.s = s_old;
        st.seg = prev_seg;
        st.x = prev_x;
        st.z = prev_z;
        st.next_cp = prev_next_cp;
        st.laps_done = prev_laps;
        *out = st;
        return 0;
    }

    int cp = (int)prev_next_cp;
    if (cp < 1 || cp > 8) cp = 1;
    int laps = (int)prev_laps;
    int lap_completed = 0;
    if (ds > 0.f) {
        float u_old = s_old;
        float u_new = s_old + ds;  // 越线时 >= 1
        while (cp <= 7 && u_old < (float)cp / 8.f && u_new >= (float)cp / 8.f) {
            cp++;
        }
        if (p.s < s_old) {  // 正向回绕跨终点线
            if (cp == 8) {
                laps++;
                lap_completed = 1;
            }
            cp = 1;
        }
    }

    st.teleported = 0;
    st.lap_completed = lap_completed;
    st.s = p.s;
    st.seg = p.seg;
    st.x = new_x;
    st.z = new_z;
    st.next_cp = (uint8_t)cp;
    st.laps_done = (uint8_t)laps;
    *out = st;
    return 0;
}
