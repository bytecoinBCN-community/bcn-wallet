/* Fast CLSAG and Bulletproofs+ verification (included by hlproofs.inc after the prover).
 * The verdicts are those of hlcrypto.py / hlbpp.py. The verifier's generator table is built in memory from generators
 * it hashes itself; the prover's embedded gens.bin is not used here. */
static ge_dsmp G_pre;
static pthread_once_t gpre_once = PTHREAD_ONCE_INIT;
static void gpre_init(void) {
	ge_p3 g;
	p_base(&g, ONE32);
	ge_dsm_precomp(&G_pre, &g);
}

/* out = sum s_i * T_i, T_i given as precomputed odd multiples; k <= 8 */
static void straus_pre(ge_p3 *out, int k, const u8 *const *s, const ge_dsmp *const *t) {
	signed char d[8][256];
	for (int i = 0; i < k; i++)
		recode(d[i], s[i]);
	int top = 255;
	for (; top >= 0; top--) {
		int any = 0;
		for (int i = 0; i < k; i++)
			any |= d[i][top];
		if (any)
			break;
	}
	ge_p2 q;
	ge_p1p1 r;
	id_p3(out);
	ge_p3_to_p2(&q, out);
	for (int b = top; b >= 0; b--) {
		ge_p2_dbl(&r, &q);
		for (int i = 0; i < k; i++) {
			int v = d[i][b];
			if (!v)
				continue;
			ge_p1p1_to_p3(out, &r);
			if (v > 0)
				ge_add(&r, out, &t[i]->ca[v / 2]);
			else
				ge_sub(&r, out, &t[i]->ca[-v / 2]);
		}
		if (b)
			ge_p1p1_to_p2(&q, &r);
		else
			ge_p1p1_to_p3(out, &r);
	}
}

/* 1 valid, 0 invalid, <0 bad input. The caller (hlcrypto) has checked n > 0, len(s) == n, I != identity, c0 < L. */
int hl_clsag_verify(const u8 *msg, int msglen, int n, const u8 *ringP, const u8 *ringC, const u8 *Cp, const u8 *c0,
                    const u8 *s, const u8 *I, const u8 *D) {
	clsag_ctx x;
	memset(&x, 0, sizeof x);
	ge_p3 cp, ki, dd, p, c3, t1, t2, hp;
	if (n <= 0 || dec(&cp, Cp) || dec(&ki, I) || dec(&dd, D))
		return -1;
	pthread_once(&gpre_once, gpre_init);
	x.n  = n;
	x.rp = ringP;
	x.rc = ringC;
	x.cp = Cp;
	buf_t b = {0};
	clsag_agg(&x, &b, I, D);
	p_mul(&t1, x.muP, &ki);
	p_mul(&t2, x.muC, &dd);
	p_add(&x.Wt, &t1, &t2);
	ge_dsmp Wt, Pp, Cq, Hq;
	ge_dsm_precomp(&Wt, &x.Wt);
	u8 c[32], cP[32], cC[32];
	s_set(c, c0);
	int rc = -1;
	for (int i = 0; i < n; i++) {
		ge_p3 L1, L2;
		if (dec(&p, ringP + 32 * i) || dec(&c3, ringC + 32 * i))
			goto done;
		/* L1 = s*G + c*(muP*P_i + muC*(C_i - Cp)), L2 = s*Hp(P_i) + c*Wt */
		p_sub(&c3, &c3, &cp);
		h2p(&hp, ringP + 32 * i, 32);
		ge_dsm_precomp(&Pp, &p);
		ge_dsm_precomp(&Cq, &c3);
		ge_dsm_precomp(&Hq, &hp);
		s_mul(cP, c, x.muP);
		s_mul(cC, c, x.muC);
		straus_pre(&L1, 3, (const u8 *const[]){s + 32 * i, cP, cC}, (const ge_dsmp *const[]){&G_pre, &Pp, &Cq});
		straus_pre(&L2, 2, (const u8 *const[]){s + 32 * i, c}, (const ge_dsmp *const[]){&Hq, &Wt});
		clsag_round(&x, &b, msg, msglen, &L1, &L2, c);
	}
	rc = memcmp(c, c0, 32) == 0;
done:
	free(b.p);
	return rc;
}

/* ---- Bulletproofs+: the verifier's own table, 2^(8w)*P of its hashed generators, rows 0.. = G, MAX_N.. = H */
static ge_cached *VT;
static int vt_n = 0;
static pthread_mutex_t vt_mu = PTHREAD_MUTEX_INITIALIZER;
static void vt_row(ge_cached *row, const ge_p3 *p) {
	ge_p3 q = *p;
	for (int w = 0; w < FW; w++) {
		ge_p3_to_cached(&row[w], &q);
		for (int k = 0; k < 8 && w + 1 < FW; k++)
			dbl_p3(&q);
	}
}
static int vt_ensure(int N) {
	gens_ensure(N);
	pthread_mutex_lock(&vt_mu);
	if (!VT)
		VT = calloc(2 * (size_t)MAX_N * FW, sizeof(ge_cached)); /* pages are touched only as rows are built */
	if (VT)
		for (; vt_n < N; vt_n++) {
			vt_row(VT + (size_t)vt_n * FW, &GV[vt_n]);
			vt_row(VT + (size_t)(MAX_N + vt_n) * FW, &HV[vt_n]);
		}
	int rc = VT ? 0 : -1;
	pthread_mutex_unlock(&vt_mu);
	return rc;
}

/* running sum of weighted verification equations */
typedef struct {
	u8 *g, *h;  /* scalars of the generators, 32 * MAX_N each */
	u8 *vs;     /* scalars of the other points */
	ge_p3 *vp;
	int nv, N;
	u8 sG[32], sH[32];
} bpp_acc;

/* add weight * equation of one proof; 0 ok, 1 malformed (invalid), -1 out of memory */
static int bpp_collect(bpp_acc *A, int m, const u8 *commitments, const u8 *proof, const u8 *weight) {
	int M = pad_m(m), N = M * NBITS, rounds = log2i(N), npts = 1 + 2 * rounds + 2, rc = -1;
	ge_p3 *pts = malloc(sizeof(ge_p3) * (size_t)npts);
	u8 *Venc = calloc((size_t)M, 32), *ypow = calloc((size_t)N + 2, 32), *z2 = calloc((size_t)M, 32),
	   *d = calloc((size_t)N, 32), *sg = calloc((size_t)N, 32), *sh = calloc((size_t)N, 32),
	   *es = calloc((size_t)rounds, 32);
	transcript t;
	memset(&t, 0, sizeof t);
	if (!pts || !Venc || !ypow || !z2 || !d || !sg || !sh || !es)
		goto done;
	rc = 1;
	for (int i = 0; i < npts; i++) { /* every proof point: prime-order subgroup, not the identity */
		u8 e32[32];
		if (hl_decode(e32, proof + 32 * i, 1) != 0 || dec(&pts[i], proof + 32 * i))
			goto done;
	}
	const u8 *tail = proof + 32 * npts;
	u8 r1[32], s1[32], d1[32], y[32], z[32], sum_y[32], sum_d[32], tt[32], x1[32], x2[32], e[32], w2[32], tv[32];
	sc_reduce32(SC(r1), tail);
	sc_reduce32(SC(s1), tail + 32);
	sc_reduce32(SC(d1), tail + 64);
	memcpy(Venc, commitments, 32 * (size_t)m);
	for (int j = m; j < M; j++)
		memcpy(Venc + 32 * j, IDENT, 32);
	tr_init(&t, M, Venc);
	bpp_setup(&t, proof, N, M, y, z, ypow, z2, d);
	s_set(sum_y, ZERO32);
	for (int k = 1; k <= N; k++)
		s_add(sum_y, sum_y, ypow + 32 * k);
	s_set(sum_d, ZERO32);
	for (int i = 0; i < N; i++) {
		s_add(sum_d, sum_d, d + 32 * i);
		s_set(sg + 32 * i, ONE32);
		s_set(sh + 32 * i, ONE32);
	}
	for (int k = 0; k < rounds; k++)
		tr_challenge(&t, proof + 32 * (1 + 2 * k), 32, proof + 32 * (2 + 2 * k), 32, es + 32 * k);
	/* all inverses (y, e_k; challenges are never 0) from one inversion: prefix products, then back */
	u8 pre[16][32], inv[32], yi[32], ei[16][32], yin[16][32];
	s_set(pre[0], y);
	for (int k = 0; k < rounds; k++)
		s_mul(pre[k + 1], pre[k], es + 32 * k);
	s_inv(inv, pre[rounds]);
	for (int k = rounds - 1; k >= 0; k--) {
		s_mul(ei[k], inv, pre[k]);
		s_mul(inv, inv, es + 32 * k);
	}
	s_set(yi, inv);
	for (int k = rounds - 1; k >= 0; k--) { /* yin[k] = y^-(N / 2^(k+1)) */
		s_set(yin[k], yi);
		s_mul(yi, yi, yi);
	}
	int n = N;
	for (int k = 0; k < rounds; k++) {
		fold_scalars_i(sg, sh, N, n, es + 32 * k, ei[k], yin[k]);
		n /= 2;
	}
	tr_challenge(&t, proof + 32 * (npts - 2), 32, proof + 32 * (npts - 1), 32, e);
#define PUTV_(a, sc, pt) (s_set((a)->vs + 32 * (a)->nv, sc), (a)->vp[(a)->nv++] = (pt))
#define PUTV(sc, pt) PUTV_(A, sc, pt)
	s_mul(w2, e, e);
	s_mul(w2, w2, weight); /* weight * e^2 */
	PUTV(w2, pts[0]);
	s_mul(x1, e, weight);
	PUTV(x1, pts[npts - 2]);
	PUTV(weight, pts[npts - 1]);
	/* H: weight * ((z*sum_y - sum_d*y^(N+1)*z - sum_y*z^2) * e^2 - r1*y*s1) */
	s_mul(tv, z, sum_y);
	s_mul(x1, sum_d, ypow + 32 * (N + 1));
	s_mul(x1, x1, z);
	s_sub(tv, tv, x1);
	s_mul(x1, sum_y, z);
	s_mul(x1, x1, z);
	s_sub(tv, tv, x1);
	s_mul(x1, tv, w2);
	s_mul(x2, r1, y);
	s_mul(x2, x2, s1);
	s_mul(x2, x2, weight);
	s_sub(x1, x1, x2);
	s_add(A->sH, A->sH, x1);
	s_mul(x1, d1, weight);
	s_sub(A->sG, A->sG, x1);
	for (int j = 0; j < m; j++) { /* padding commitments are the identity */
		ge_p3 v;
		if (dec(&v, Venc + 32 * j))
			goto done;
		s_mul(tt, z2 + 32 * j, ypow + 32 * (N + 1));
		s_mul(tt, tt, w2);
		PUTV(tt, v);
	}
	for (int k = 0; k < rounds; k++) {
		s_mul(tt, es + 32 * k, es + 32 * k);
		s_mul(tt, tt, w2);
		PUTV(tt, pts[1 + 2 * k]);
		s_mul(tt, ei[k], ei[k]);
		s_mul(tt, tt, w2);
		PUTV(tt, pts[2 + 2 * k]);
	}
	u8 re[32], se[32], mz[32];
	s_mul(re, r1, e);
	s_mul(re, re, weight);
	s_mul(se, s1, e);
	s_mul(se, se, weight);
	s_mul(mz, z, w2);
	for (int i = 0; i < N; i++) {
		s_mul(tt, re, sg + 32 * i);
		s_add(tt, tt, mz);
		s_sub(A->g + 32 * i, A->g + 32 * i, tt); /* -z e^2 - r1 e sg_i */
		s_mul(tt, d + 32 * i, ypow + 32 * (N - i));
		s_add(tt, tt, z);
		s_mul(tt, tt, w2);
		s_mul(x1, se, sh + 32 * i);
		s_sub(tt, tt, x1);
		s_add(A->h + 32 * i, A->h + 32 * i, tt); /* (d_i y^(N-i) + z) e^2 - s1 e sh_i */
	}
	if (N > A->N)
		A->N = N;
	rc = 0;
done:
	free(t.b.p);
	free(pts); free(Venc); free(ypow); free(z2); free(d); free(sg); free(sh); free(es);
	return rc;
}

/* k proofs in one equation: 1 if all are valid, 0 if at least one is not (or, with probability ~2^-252 over the
 * weights, by accident 1). commitments and proofs are concatenated; weights: 32*k nonzero random scalars the prover
 * cannot know. Wrong weights never reject a batch of valid proofs. <0: out of memory */
int hl_bpp_verify_batch(int k, const int *ms, const u8 *commitments, const u8 *proofs, const u8 *weights) {
	size_t nv = 2;
	int maxN = 0, rc = -1;
	for (int i = 0; i < k; i++) {
		if (ms[i] < 1 || ms[i] > MAX_M)
			return 0;
		int N = pad_m(ms[i]) * NBITS;
		nv += 3 + (size_t)ms[i] + 2 * (size_t)log2i(N);
		if (N > maxN)
			maxN = N;
	}
	if (k <= 0)
		return 1;
	bpp_acc A;
	memset(&A, 0, sizeof A);
	A.g       = calloc((size_t)maxN, 32);
	A.h       = calloc((size_t)maxN, 32);
	A.vs      = calloc(nv, 32);
	A.vp      = malloc(sizeof(ge_p3) * nv);
	int *idx  = malloc(sizeof(int) * 2 * (size_t)maxN);
	if (!A.g || !A.h || !A.vs || !A.vp || !idx || vt_ensure(maxN))
		goto done;
	for (int i = 0; i < k; i++) {
		int r = bpp_collect(&A, ms[i], commitments, proofs, weights + 32 * i);
		if (r) {
			rc = r < 0 ? -1 : 0;
			goto done;
		}
		commitments += 32 * (size_t)ms[i];
		proofs += hl_bpp_proof_size(ms[i]);
	}
	ge_p3 p, sum;
	p_base(&p, ONE32);
	bpp_acc *pa = &A;
	PUTV_(pa, A.sG, p);
	dec(&p, H_BYTES);
	PUTV_(pa, A.sH, p);
	for (int i = 0; i < A.N; i++) {
		idx[i]        = i;
		idx[maxN + i] = MAX_N + i;
	}
	job jg = {.n = A.N, .s = A.g, .idx = idx, .tab = VT}, jh = {.n = A.N, .s = A.h, .idx = idx + maxN, .tab = VT};
	if (run2(&jg, &jh) || (A.nv > 400 ? msm(&sum, A.nv, A.vs, A.vp) : straus(&sum, A.nv, A.vs, A.vp)))
		goto done;
	add_p3(&sum, &jg.out);
	add_p3(&sum, &jh.out);
	u8 e[32];
	enc(e, &sum);
	rc = memcmp(e, IDENT, 32) == 0;
done:
	free(A.g); free(A.h); free(A.vs); free(A.vp); free(idx);
	return rc;
}

/* 1 valid, 0 invalid: exactly the single-proof equation (weight 1) */
int hl_bpp_verify(int m, const u8 *commitments, const u8 *proof, int plen) {
	if (m < 1 || m > MAX_M || plen != hl_bpp_proof_size(m))
		return 0;
	return hl_bpp_verify_batch(1, &m, commitments, proof, ONE32);
}
