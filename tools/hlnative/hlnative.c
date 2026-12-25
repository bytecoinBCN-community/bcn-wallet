/* Native curve arithmetic for the hidden layer: a thin wrapper over Bytecoin's own crypto-ops (ref10, the code
 * bytecoind itself runs). Points travel as canonical 32-byte encodings, scalars as 32-byte little endian (< 2^255).
 * Every function returns 0 on success, < 0 if an input is not a curve point.
 * Built by native/build.sh, used from hlcrypto.py through ctypes. Not constant-time-audited (vartime decode). */
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "crypto-ops.h"

typedef unsigned char u8;

static const u8 IDENT[32] = {1};
static const u8 L_BYTES[32] = {0xed, 0xd3, 0xf5, 0x5c, 0x1a, 0x63, 0x12, 0x58, 0xd6, 0x9c, 0xf7, 0xa2, 0xde, 0xf9, 0xde, 0x14,
                               0,    0,    0,    0,    0,    0,    0,    0,    0,    0,    0,    0,    0,    0,    0,    0x10};

static int dec(ge_p3 *p, const u8 *b) { return ge_frombytes_vartime(p, (const struct cryptoEllipticCurvePoint *)b); }
static void enc(u8 *out, const ge_p3 *p) { ge_p3_tobytes((struct cryptoEllipticCurvePoint *)out, p); }

/* decode + optional prime-order check; writes the canonical encoding.
 * 0 ok, -1 not a curve point, -2 identity (when checked), -3 not in the prime-order subgroup */
int hl_decode(u8 *out, const u8 *b, int check_subgroup) {
	ge_p3 p;
	ge_dsmp q;
	if (dec(&p, b) != 0)
		return -1;
	enc(out, &p);
	if (!check_subgroup)
		return 0;
	if (memcmp(out, IDENT, 32) == 0)
		return -2;
	ge_dsm_precomp(&q, &p); /* Bytecoin's own check, as in key_in_main_subgroup */
	return ge_check_subgroup_precomp_vartime(&q) == 0 ? 0 : -3;
}

int hl_add(u8 *out, const u8 *a, const u8 *b) {
	ge_p3 A, B;
	ge_cached c;
	ge_p1p1 r;
	if (dec(&A, a) || dec(&B, b))
		return -1;
	ge_p3_to_cached(&c, &B);
	ge_add(&r, &A, &c);
	ge_p1p1_to_p3(&A, &r);
	enc(out, &A);
	return 0;
}

int hl_sub(u8 *out, const u8 *a, const u8 *b) {
	ge_p3 A, B;
	ge_cached c;
	ge_p1p1 r;
	if (dec(&A, a) || dec(&B, b))
		return -1;
	ge_p3_to_cached(&c, &B);
	ge_sub(&r, &A, &c);
	ge_p1p1_to_p3(&A, &r);
	enc(out, &A);
	return 0;
}

int hl_mul(u8 *out, const u8 *s, const u8 *a) {
	ge_p3 A, R;
	if (dec(&A, a))
		return -1;
	ge_scalarmult3(&R, (const struct cryptoEllipticCurveScalar *)s, &A);
	enc(out, &R);
	return 0;
}

int hl_basemul(u8 *out, const u8 *s) {
	ge_p3 R;
	ge_scalarmult_base(&R, (const struct cryptoEllipticCurveScalar *)s);
	enc(out, &R);
	return 0;
}

int hl_mul8(u8 *out, const u8 *a) {
	ge_p3 A;
	ge_p1p1 r;
	if (dec(&A, a))
		return -1;
	ge_mul8(&r, &A);
	ge_p1p1_to_p3(&A, &r);
	enc(out, &A);
	return 0;
}

static void add_p3(ge_p3 *acc, const ge_p3 *q) {
	ge_cached c;
	ge_p1p1 r;
	ge_p3_to_cached(&c, q);
	ge_add(&r, acc, &c);
	ge_p1p1_to_p3(acc, &r);
}

static void dbl_p3(ge_p3 *p) {
	ge_p2 q;
	ge_p1p1 r;
	ge_p3_to_p2(&q, p);
	ge_p2_dbl(&r, &q);
	ge_p1p1_to_p3(p, &r);
}

static unsigned window(const u8 *s, int shift, int c) { /* bits [shift, shift+c) of a 256-bit little-endian scalar */
	unsigned v = 0;
	for (int i = c - 1; i >= 0; i--) {
		int b = shift + i;
		v = (v << 1) | (b < 256 ? (s[b >> 3] >> (b & 7)) & 1 : 0);
	}
	return v;
}

/* sum s_i * P_i (n terms, scalars reduced mod L): Pippenger's bucket method, same algorithm as hlcrypto.py */
static int msm(ge_p3 *out, int n, const u8 *scalars, const ge_p3 *pts) {
	ge_p3 acc, *bk = NULL;
	ge_cached *pc = NULL;
	int rc = -1;
	dec(&acc, IDENT);
	if (n <= 0) {
		*out = acc;
		return 0;
	}
	if (n < 16) { /* few terms: plain multiplications are cheaper than 2^c buckets per window */
		for (int i = 0; i < n; i++) {
			ge_p3 t;
			ge_scalarmult3(&t, (const struct cryptoEllipticCurveScalar *)(scalars + 32 * i), &pts[i]);
			add_p3(&acc, &t);
		}
		*out = acc;
		return 0;
	}
	/* window width with the fewest additions: ceil(253/c) windows of (n point additions + 2 per bucket) */
	int c = 2;
	long best = -1;
	for (int k = 2; k <= 12; k++) {
		long cost = (long)((253 + k - 1) / k) * ((long)n + (2L << k));
		if (best < 0 || cost < best) {
			best = cost;
			c = k;
		}
	}
	unsigned nb = 1u << c;
	bk = (ge_p3 *)malloc(sizeof(ge_p3) * nb);
	pc = (ge_cached *)malloc(sizeof(ge_cached) * (size_t)n);
	unsigned char *used = (unsigned char *)malloc(nb);
	if (!bk || !used || !pc)
		goto done;
	for (int i = 0; i < n; i++) /* converted once, not once per window */
		ge_p3_to_cached(&pc[i], &pts[i]);
	for (int shift = ((253 + c - 1) / c) * c - c; shift >= 0; shift -= c) {
		for (int k = 0; k < c; k++)
			dbl_p3(&acc);
		memset(used, 0, nb);
		for (int i = 0; i < n; i++) {
			unsigned w = window(scalars + 32 * i, shift, c);
			if (!w)
				continue;
			if (used[w]) {
				ge_p1p1 r;
				ge_add(&r, &bk[w], &pc[i]);
				ge_p1p1_to_p3(&bk[w], &r);
			} else {
				bk[w]   = pts[i];
				used[w] = 1;
			}
		}
		ge_p3 run, tot;
		dec(&run, IDENT);
		dec(&tot, IDENT);
		for (int w = (int)nb - 1; w >= 1; w--) {
			if (used[w])
				add_p3(&run, &bk[w]);
			add_p3(&tot, &run);
		}
		add_p3(&acc, &tot);
	}
	*out = acc;
	rc = 0;
done:
	free(bk);
	free(pc);
	free(used);
	return rc;
}

int hl_multiexp(u8 *out, int n, const u8 *scalars, const u8 *points) {
	ge_p3 acc, *pts = (ge_p3 *)malloc(sizeof(ge_p3) * (size_t)(n > 0 ? n : 1));
	int rc = -1;
	if (!pts)
		return -1;
	for (int i = 0; i < n; i++)
		if (dec(&pts[i], points + 32 * i))
			goto done;
	if (msm(&acc, n, scalars, pts) == 0) {
		enc(out, &acc);
		rc = 0;
	}
done:
	free(pts);
	return rc;
}

#include "hlproofs.inc"
