/* CLSAG and Bulletproofs+ in C, step for step the algorithms of hlcrypto.py / hlbpp.py (same hashes, same
 * transcript, same equations), so results are bit-identical; test_proofs.py checks that. Included by hlnative.c.
 * Randomness is passed in by the caller (Python draws it), so the C and Python provers can be compared exactly. */
#ifndef HL_OWN_SHA512
#include <openssl/evp.h>
#endif
#include <pthread.h>

#define SC(x) ((struct cryptoEllipticCurveScalar *)(x))
#define CSC(x) ((const struct cryptoEllipticCurveScalar *)(x))

static const u8 ZERO32[32] = {0};
static const u8 ONE32[32]  = {1};
static const u8 H_BYTES[32] = {0x8b, 0x65, 0x59, 0x70, 0x15, 0x37, 0x99, 0xaf, 0x2a, 0xea, 0xdc, 0x9f, 0xf1, 0xad, 0xd0, 0xea,
                               0x6c, 0x72, 0x51, 0xd5, 0x41, 0x54, 0xcf, 0xa9, 0x2c, 0x17, 0x3a, 0x0d, 0xd3, 0x9c, 0x1f, 0x94};

/* ---- scalars mod L (32-byte little endian, reduced) */
static void s_add(u8 *r, const u8 *a, const u8 *b) { sc_add(SC(r), CSC(a), CSC(b)); }
static void s_sub(u8 *r, const u8 *a, const u8 *b) { sc_sub(SC(r), CSC(a), CSC(b)); }
static void s_mul(u8 *r, const u8 *a, const u8 *b) { sc_mul(SC(r), CSC(a), CSC(b)); }
static void s_neg(u8 *r, const u8 *a) { sc_sub(SC(r), CSC(ZERO32), CSC(a)); }
static void s_set(u8 *r, const u8 *a) { memcpy(r, a, 32); }
static int s_zero(const u8 *a) { return memcmp(a, ZERO32, 32) == 0; }
static void s_u64(u8 *r, uint64_t v) {
	memset(r, 0, 32);
	for (int i = 0; i < 8; i++)
		r[i] = (u8)(v >> (8 * i));
}
static void s_inv(u8 *r, const u8 *a) { /* a^(L-2), as Python pow(a, L - 2, L) */
	u8 e[32], acc[32], base[32];
	memcpy(e, L_BYTES, 32);
	e[0] -= 2; /* L ends in 0xed: no borrow */
	s_set(acc, ONE32);
	s_set(base, a);
	for (int bit = 0; bit < 253; bit++) {
		if ((e[bit >> 3] >> (bit & 7)) & 1)
			s_mul(acc, acc, base);
		s_mul(base, base, base);
	}
	s_set(r, acc);
}

/* ---- hs(domain, parts...): SHA-512("BCN-HL1/" domain 0x00 (len32 part)*) mod L */
typedef struct {
	u8 *p;
	size_t n, cap;
} buf_t;
static void bput(buf_t *b, const void *d, size_t n) {
	if (b->n + n > b->cap) {
		size_t c = b->cap ? b->cap : 256;
		while (c < b->n + n)
			c *= 2;
		b->p   = (u8 *)realloc(b->p, c);
		b->cap = c;
	}
	memcpy(b->p + b->n, d, n);
	b->n += n;
}
static void hs_begin(buf_t *b, const char *domain) {
	b->n = 0;
	bput(b, "BCN-HL1/", 8);
	bput(b, domain, strlen(domain));
	u8 z = 0;
	bput(b, &z, 1);
}
static void hs_part(buf_t *b, const void *d, size_t n) {
	u8 l[4] = {(u8)n, (u8)(n >> 8), (u8)(n >> 16), (u8)(n >> 24)};
	bput(b, l, 4);
	bput(b, d, n);
}
#ifdef HL_OWN_SHA512
#include "sha512.inc"
#else
static void sha512(const u8 *d, size_t n, u8 out[64]) {
	unsigned int ol = 0;
	EVP_Digest(d, n, out, &ol, EVP_sha512(), NULL);
}
#endif
static void hs_end(buf_t *b, u8 out[32]) {
	u8 h[64];
	sha512(b->p, b->n, h);
	sc_reduce64(SC(out), h);
}

/* ---- hash_to_point: try-and-increment on SHA-512("BCN-HL1/h2p" data ctr32)[:32], then *8 */
static void h2p(ge_p3 *r, const u8 *data, size_t n) {
	buf_t b = {0};
	for (uint32_t ctr = 0;; ctr++) {
		b.n = 0;
		bput(&b, "BCN-HL1/h2p", 11);
		bput(&b, data, n);
		u8 c4[4] = {(u8)ctr, (u8)(ctr >> 8), (u8)(ctr >> 16), (u8)(ctr >> 24)};
		bput(&b, c4, 4);
		u8 h[64], e[32];
		sha512(b.p, b.n, h);
		ge_p3 p;
		if (dec(&p, h))
			continue;
		ge_p1p1 t;
		ge_mul8(&t, &p);
		ge_p1p1_to_p3(r, &t);
		enc(e, r);
		if (memcmp(e, IDENT, 32) != 0)
			break;
	}
	free(b.p);
}

/* SHA-512 for callers without a fast one (the JavaScript wallet). 0 */
int hl_sha512(u8 *out, const u8 *data, int n) {
	if (n < 0)
		return -1;
	sha512(data, (size_t)n, out);
	return 0;
}

/* Wallet scan, many outputs per call: shared_i = a*R_i (R decoded without the subgroup check, as hlwallet does)
 * and view tag_i = SHA-512("BCN-HL1/viewtag" shared_i index_i)[0] (hlproto.view_tag). idx: 4-byte little-endian
 * output indices within their tx. ok_i = 0 if R_i is not a curve point (then shared_i, tag_i are 0). Returns 0. */
int hl_view_tags(int n, const u8 *a, const u8 *Rs, const u8 *idx, u8 *shared, u8 *tags, u8 *ok) {
	u8 msg[15 + 32 + 4], h[64];
	memcpy(msg, "BCN-HL1/viewtag", 15);
	for (int i = 0; i < n; i++) {
		ge_p3 R, S;
		u8 *sh = shared + 32 * (size_t)i;
		if (dec(&R, Rs + 32 * (size_t)i)) {
			memset(sh, 0, 32);
			tags[i] = 0;
			ok[i]   = 0;
			continue;
		}
		ge_scalarmult3(&S, (const struct cryptoEllipticCurveScalar *)a, &R);
		enc(sh, &S);
		memcpy(msg + 15, sh, 32);
		memcpy(msg + 47, idx + 4 * (size_t)i, 4);
		sha512(msg, sizeof msg, h);
		tags[i] = h[0];
		ok[i]   = 1;
	}
	return 0;
}

int hl_h2p(u8 *out, const u8 *data, int n) {
	ge_p3 r;
	h2p(&r, data, (size_t)n);
	enc(out, &r);
	return 0;
}

/* ---- small point helpers */
static void p_mul(ge_p3 *r, const u8 *s, const ge_p3 *a) { ge_scalarmult3(r, CSC(s), a); }
static void p_base(ge_p3 *r, const u8 *s) { ge_scalarmult_base(r, CSC(s)); }
static void p_add(ge_p3 *r, const ge_p3 *a, const ge_p3 *b) {
	ge_p3 t = *a;
	add_p3(&t, b);
	*r = t;
}
static void p_sub(ge_p3 *r, const ge_p3 *a, const ge_p3 *b) {
	ge_cached c;
	ge_p1p1 t;
	ge_p3_to_cached(&c, b);
	ge_sub(&t, a, &c);
	ge_p1p1_to_p3(r, &t);
}

/* ======================= CLSAG ======================= */
typedef struct {
	int n;
	ge_p3 *P, *C, Cp, I, D, *W, Wt, *Hp;
	ge_dsmp Wt_pre; /* Wt is the same for every ring member: precomputed once for the double multiplications */
	u8 muP[32], muC[32];
	const u8 *rp, *rc, *cp;
} clsag_ctx;

static void clsag_agg(clsag_ctx *x, buf_t *b, const u8 *I, const u8 *D) { /* muP, muC */
	const char *dom[2] = {"clsag_agg_0", "clsag_agg_1"};
	for (int k = 0; k < 2; k++) {
		hs_begin(b, dom[k]);
		hs_part(b, x->rp, 32 * (size_t)x->n);
		hs_part(b, x->rc, 32 * (size_t)x->n);
		hs_part(b, I, 32);
		hs_part(b, D, 32);
		hs_part(b, x->cp, 32);
		hs_end(b, k ? x->muC : x->muP);
	}
}
static int clsag_setup(clsag_ctx *x, int n, const u8 *ringP, const u8 *ringC, const u8 *Cp, const u8 *I, const u8 *D) {
	x->n  = n;
	x->rp = ringP;
	x->rc = ringC;
	x->cp = Cp;
	x->P  = (ge_p3 *)malloc(sizeof(ge_p3) * n);
	x->C  = (ge_p3 *)malloc(sizeof(ge_p3) * n);
	x->W  = (ge_p3 *)malloc(sizeof(ge_p3) * n);
	x->Hp = (ge_p3 *)malloc(sizeof(ge_p3) * n);
	if (!x->P || !x->C || !x->W || !x->Hp)
		return -1;
	if (dec(&x->Cp, Cp) || dec(&x->I, I) || dec(&x->D, D))
		return -1;
	for (int i = 0; i < n; i++)
		if (dec(&x->P[i], ringP + 32 * i) || dec(&x->C[i], ringC + 32 * i))
			return -1;
	buf_t b = {0};
	clsag_agg(x, &b, I, D);
	free(b.p);
	ge_p3 t1, t2;
	p_mul(&t1, x->muP, &x->I);
	p_mul(&t2, x->muC, &x->D);
	p_add(&x->Wt, &t1, &t2);
	ge_dsm_precomp(&x->Wt_pre, &x->Wt);
	for (int i = 0; i < n; i++) {
		p_mul(&t1, x->muP, &x->P[i]);
		p_sub(&t2, &x->C[i], &x->Cp);
		p_mul(&t2, x->muC, &t2);
		p_add(&x->W[i], &t1, &t2);
		h2p(&x->Hp[i], ringP + 32 * i, 32);
	}
	return 0;
}
static void clsag_free(clsag_ctx *x) {
	free(x->P);
	free(x->C);
	free(x->W);
	free(x->Hp);
}
/* c_out = hs("clsag_round", rp, rc, Cp, msg, L1, L2) */
static void clsag_round(clsag_ctx *x, buf_t *b, const u8 *msg, int msglen, const ge_p3 *L1, const ge_p3 *L2, u8 *c_out) {
	u8 e1[32], e2[32];
	enc(e1, L1);
	enc(e2, L2);
	hs_begin(b, "clsag_round");
	hs_part(b, x->rp, 32 * (size_t)x->n);
	hs_part(b, x->rc, 32 * (size_t)x->n);
	hs_part(b, x->cp, 32);
	hs_part(b, msg, (size_t)msglen);
	hs_part(b, e1, 32);
	hs_part(b, e2, 32);
	hs_end(b, c_out);
}
/* L1 = s*G + W_i*c, L2 = s*Hp_i + Wt*c, each as one double-scalar multiplication (s, c reduced mod L) */
static void clsag_step(clsag_ctx *x, int i, const u8 *s, const u8 *c, ge_p3 *L1, ge_p3 *L2) {
	ge_double_scalarmult_base_vartime3(L1, CSC(c), &x->W[i], CSC(s));
	ge_double_scalarmult_precomp_vartime3(L2, CSC(s), &x->Hp[i], CSC(c), &x->Wt_pre);
}

/* rnd: a, then s for i = l+1, l+2, ... (mod n, n-1 values), the order hlcrypto.clsag_sign draws them */
int hl_clsag_sign(const u8 *msg, int msglen, int n, const u8 *ringP, const u8 *ringC, const u8 *Cp, int l, const u8 *p,
                  const u8 *z, const u8 *rnd, u8 *c0_out, u8 *s_out, u8 *I_out, u8 *D_out) {
	clsag_ctx x;
	memset(&x, 0, sizeof x);
	int rc = -1;
	if (n <= 0 || l < 0 || l >= n)
		return -1;
	ge_p3 Hl, I, D;
	h2p(&Hl, ringP + 32 * l, 32);
	p_mul(&I, p, &Hl);
	p_mul(&D, z, &Hl);
	enc(I_out, &I);
	enc(D_out, &D);
	u8 *c = (u8 *)calloc((size_t)n, 32);
	if (!c || clsag_setup(&x, n, ringP, ringC, Cp, I_out, D_out))
		goto done;
	buf_t b = {0};
	const u8 *a = rnd;
	ge_p3 L1, L2;
	p_base(&L1, a);
	p_mul(&L2, a, &Hl);
	clsag_round(&x, &b, msg, msglen, &L1, &L2, c + 32 * ((l + 1) % n));
	memset(s_out, 0, 32 * (size_t)n);
	int k = 1;
	for (int i = (l + 1) % n; i != l; i = (i + 1) % n) {
		s_set(s_out + 32 * i, rnd + 32 * k++);
		clsag_step(&x, i, s_out + 32 * i, c + 32 * i, &L1, &L2);
		clsag_round(&x, &b, msg, msglen, &L1, &L2, c + 32 * ((i + 1) % n));
	}
	free(b.p);
	u8 t1[32], t2[32];
	s_mul(t1, x.muP, p);
	s_mul(t2, x.muC, z);
	s_add(t1, t1, t2);
	s_mul(t1, c + 32 * l, t1);
	s_sub(s_out + 32 * l, a, t1);
	memcpy(c0_out, c, 32);
	rc = 0;
done:
	free(c);
	clsag_free(&x);
	return rc;
}

/* ======================= Bulletproofs+ ======================= */
#define NBITS 64
#define MAX_M 16
#define MAX_N (MAX_M * NBITS)
static ge_p3 GV[MAX_N], HV[MAX_N];
static int gens_n = 0;
static pthread_mutex_t gens_mu = PTHREAD_MUTEX_INITIALIZER;
static void gens_ensure(int N) { /* generators 0..N-1 by hashing, only as many as needed */
	pthread_mutex_lock(&gens_mu);
	for (; gens_n < N; gens_n++) {
		u8 d[17];
		memcpy(d, "BCN-HL1/bpp/G", 13);
		for (int k = 0; k < 4; k++)
			d[13 + k] = (u8)((unsigned)gens_n >> (8 * k));
		h2p(&GV[gens_n], d, 17);
		d[12] = 'H';
		h2p(&HV[gens_n], d, 17);
	}
	pthread_mutex_unlock(&gens_mu);
}
typedef struct {
	u8 state[32];
	buf_t b;
} transcript;
static void tr_init(transcript *t, int M, const u8 *V /* 32*M */) {
	memset(t, 0, sizeof *t);
	u8 m2[2] = {(u8)M, (u8)(M >> 8)};
	hs_begin(&t->b, "bpp_init");
	hs_part(&t->b, m2, 2);
	for (int j = 0; j < M; j++)
		hs_part(&t->b, V + 32 * j, 32);
	hs_end(&t->b, t->state);
}
/* state = hs("bpp_step", state, items...) until nonzero */
static void tr_challenge(transcript *t, const u8 *i1, size_t n1, const u8 *i2, size_t n2, u8 *out) {
	do {
		u8 prev[32];
		memcpy(prev, t->state, 32);
		hs_begin(&t->b, "bpp_step");
		hs_part(&t->b, prev, 32);
		if (i1)
			hs_part(&t->b, i1, n1);
		if (i2)
			hs_part(&t->b, i2, n2);
		hs_end(&t->b, t->state);
	} while (s_zero(t->state));
	memcpy(out, t->state, 32);
}

static int pad_m(int m) {
	int p = 1;
	while (p < m)
		p *= 2;
	return p;
}
static int log2i(int n) {
	int r = 0;
	while ((1 << (r + 1)) <= n)
		r++;
	return r;
}
int hl_bpp_proof_size(int m) { return 32 + 64 * log2i(pad_m(m) * NBITS) + 64 + 96; }

/* common setup: y, z, ypow[0..N+1], z2[j] = z^(2(j+1)), d[j*64+k] = z2[j] * 2^k */
static void bpp_setup(transcript *t, const u8 *Aenc, int N, int M, u8 *y, u8 *z, u8 *ypow, u8 *z2, u8 *d) {
	tr_challenge(t, Aenc, 32, NULL, 0, y);
	tr_challenge(t, (const u8 *)"z", 1, NULL, 0, z);
	s_set(ypow, ONE32);
	for (int k = 1; k <= N + 1; k++)
		s_mul(ypow + 32 * k, ypow + 32 * (k - 1), y);
	u8 zz[32];
	s_mul(zz, z, z);
	s_set(z2, zz);
	for (int j = 1; j < M; j++)
		s_mul(z2 + 32 * j, z2 + 32 * (j - 1), zz);
	for (int j = 0; j < M; j++) {
		u8 p2[32];
		s_set(p2, ONE32);
		for (int k = 0; k < NBITS; k++) {
			s_mul(d + 32 * (j * NBITS + k), z2 + 32 * j, p2);
			s_add(p2, p2, p2);
		}
	}
}

static void fold_scalars_i(u8 *sg, u8 *sh, int N, int n, const u8 *e, const u8 *ei, const u8 *yin2) {
	u8 eg_hi[32];
	s_mul(eg_hi, e, yin2);
	int n2 = n / 2;
	for (int j = 0; j < N; j++) {
		if (j % n < n2) {
			s_mul(sg + 32 * j, sg + 32 * j, ei);
			s_mul(sh + 32 * j, sh + 32 * j, e);
		} else {
			s_mul(sg + 32 * j, sg + 32 * j, eg_hi);
			s_mul(sh + 32 * j, sh + 32 * j, ei);
		}
	}
}
static void fold_scalars(u8 *sg, u8 *sh, int N, int n, const u8 *e, const u8 *yin2) {
	u8 ei[32];
	s_inv(ei, e);
	fold_scalars_i(sg, sh, N, n, e, ei, yin2);
}
static void wip(u8 *r, const u8 *a, const u8 *b, int n, const u8 *y) {
	u8 acc[32], yp[32], t[32];
	s_set(acc, ZERO32);
	s_set(yp, y);
	for (int i = 0; i < n; i++) {
		s_mul(t, a + 32 * i, b + 32 * i);
		s_mul(t, t, yp);
		s_add(acc, acc, t);
		s_mul(yp, yp, y);
	}
	s_set(r, acc);
}

#include "hlprover.inc"

#ifndef HL_GEN_TABLE
#include "hlverify.inc"
#endif
