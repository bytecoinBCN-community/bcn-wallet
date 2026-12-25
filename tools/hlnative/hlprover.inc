/* Fast Bulletproofs+ prover (included by hlproofs.inc). Same group elements, hence the same bytes, as hlbpp.py:
 *  - A has coefficients 0 / +-1: N additions;
 *  - the generators are constants: gens.bin (made by build.sh) holds 2^(8w)*P for all of them, so a sum over them
 *    needs no doublings, one set of 128 buckets and signed base-256 digits;
 *  - at the cheapest round the generators are folded once into nf + nf points; later sums are short (Straus);
 *  - L and R (and the two halves of the fold) run in two threads.
 * The verifier does NOT use the table (it hashes the generators itself), so a bad table can only give proofs that
 * are rejected. Not constant-time. */
#define FW 32                       /* base-256 digits of a scalar */
#define FIX_G (2 * MAX_N)           /* table rows: G vector, H vector, base G, value base H */
#define FIX_H (2 * MAX_N + 1)
#define FIX_ROWS (2 * MAX_N + 2)

#ifdef HL_GEN_TABLE
static void table_row(FILE *f, const ge_p3 *p) {
	ge_p3 q = *p;
	for (int w = 0; w < FW; w++) {
		ge_cached c;
		ge_p3_to_cached(&c, &q);
		fwrite(&c, sizeof c, 1, f);
		for (int k = 0; k < 8; k++)
			dbl_p3(&q);
	}
}
int main(int argc, char **argv) {
	FILE *f = fopen(argv[1], "wb");
	ge_p3 p;
	if (argc != 2 || !f)
		return 1;
	gens_ensure(MAX_N);
	for (int i = 0; i < MAX_N; i++)
		table_row(f, &GV[i]);
	for (int i = 0; i < MAX_N; i++)
		table_row(f, &HV[i]);
	p_base(&p, ONE32);
	table_row(f, &p);
	dec(&p, H_BYTES);
	table_row(f, &p);
	return fclose(f);
}
#else
#ifdef HL_RUNTIME_TABLE
/* WebAssembly build: no 10.6 MB embedded table. Rows are made in memory on first use, only for the generators a
 * proof needs (2 outputs: 128 + 128 rows, 1.3 MB), and kept for the next proofs. Same rows, same proofs. */
static ge_cached *fix_tab; /* cap G rows, cap H rows, then base G and value base H */
static int fix_cap = 0, fix_n = 0;
static void row_mem(ge_cached *dst, const ge_p3 *p) {
	ge_p3 q = *p;
	for (int w = 0; w < FW; w++) {
		ge_p3_to_cached(&dst[w], &q);
		for (int k = 0; k < 8; k++)
			dbl_p3(&q);
	}
}
static const ge_cached *fix_row(int i) {
	if (i == FIX_G)
		return fix_tab + (size_t)(2 * fix_cap) * FW;
	if (i == FIX_H)
		return fix_tab + (size_t)(2 * fix_cap + 1) * FW;
	return fix_tab + (size_t)(i < MAX_N ? i : fix_cap + i - MAX_N) * FW;
}
static int fix_ensure(int N) {
	if (N > fix_cap) { /* new layout for N generators; rows are copied over, the bases made again */
		ge_cached *t = malloc(sizeof(ge_cached) * (size_t)(2 * N + 2) * FW);
		if (!t)
			return -1;
		for (int i = 0; i < fix_n; i++) {
			memcpy(t + (size_t)i * FW, fix_tab + (size_t)i * FW, sizeof(ge_cached) * FW);
			memcpy(t + (size_t)(N + i) * FW, fix_tab + (size_t)(fix_cap + i) * FW, sizeof(ge_cached) * FW);
		}
		free(fix_tab);
		fix_tab = t;
		fix_cap = N;
		ge_p3 p;
		p_base(&p, ONE32);
		row_mem(fix_tab + (size_t)(2 * N) * FW, &p);
		dec(&p, H_BYTES);
		row_mem(fix_tab + (size_t)(2 * N + 1) * FW, &p);
	}
	gens_ensure(N);
	for (; fix_n < N; fix_n++) {
		row_mem(fix_tab + (size_t)fix_n * FW, &GV[fix_n]);
		row_mem(fix_tab + (size_t)(fix_cap + fix_n) * FW, &HV[fix_n]);
	}
	return 0;
}
#define FIX_READY(N) (fix_ensure(N) == 0)
#else
__asm__(".section .rodata\n.balign 64\n.global hl_fix_tab\n.hidden hl_fix_tab\nhl_fix_tab:\n.incbin \"gens.bin\"\n"
        ".global hl_fix_end\n.hidden hl_fix_end\nhl_fix_end:\n.previous\n");
extern const ge_cached hl_fix_tab[] __attribute__((visibility("hidden")));
extern const ge_cached hl_fix_end[] __attribute__((visibility("hidden")));
static const ge_cached *fix_row(int i) { return hl_fix_tab + (size_t)i * FW; }
#define FIX_READY(N) (hl_fix_end - hl_fix_tab == FIX_ROWS * FW)
#endif

static void id_p3(ge_p3 *p) {
	fe_0(p->X);
	fe_1(p->Y);
	fe_1(p->Z);
	fe_0(p->T);
}
static void addc(ge_p3 *a, const ge_cached *c, int neg) {
	ge_p1p1 r;
	if (neg)
		ge_sub(&r, a, c);
	else
		ge_add(&r, a, c);
	ge_p1p1_to_p3(a, &r);
}

/* out = sum s_i * row(idx_i); tab NULL: the prover's table */
static void fix_msm(ge_p3 *out, int n, const u8 *s, const int *idx, const ge_cached *tab) {
	ge_p3 bk[129], run, tot;
	u8 used[129] = {0};
	for (int i = 0; i < n; i++) {
		const ge_cached *row = tab ? tab + (size_t)idx[i] * FW : fix_row(idx[i]);
		int carry = 0;
		for (int w = 0; w < FW; w++) {
			int v = s[32 * i + w] + carry;
			carry = v >= 128;
			v -= carry << 8;
			if (!v)
				continue;
			int neg = v < 0, k = neg ? -v : v;
			if (!used[k]) {
				id_p3(&bk[k]);
				used[k] = 1;
			}
			addc(&bk[k], &row[w], neg);
		}
	}
	id_p3(&run);
	id_p3(&tot);
	for (int k = 128; k >= 1; k--) {
		if (used[k])
			add_p3(&run, &bk[k]);
		add_p3(&tot, &run);
	}
	*out = tot;
}

/* sliding-window recoding (ref10 slide): odd digits -15..15 */
static void recode(signed char *r, const u8 *a) {
	for (int i = 0; i < 256; i++)
		r[i] = 1 & (a[i >> 3] >> (i & 7));
	for (int i = 0; i < 256; i++) {
		if (!r[i])
			continue;
		for (int b = 1; b <= 6 && i + b < 256; b++) {
			if (!r[i + b])
				continue;
			if (r[i] + (r[i + b] << b) <= 15) {
				r[i] = (signed char)(r[i] + (r[i + b] << b));
				r[i + b] = 0;
			} else if (r[i] - (r[i + b] << b) >= -15) {
				r[i] = (signed char)(r[i] - (r[i + b] << b));
				for (int k = i + b; k < 256; k++) {
					if (!r[k]) {
						r[k] = 1;
						break;
					}
					r[k] = 0;
				}
			} else
				break;
		}
	}
}
/* out = sum s_i * P_i for few arbitrary points: Straus with shared doublings. 0 ok */
static int straus(ge_p3 *out, int n, const u8 *s, const ge_p3 *p) {
	ge_dsmp *t     = malloc(sizeof(ge_dsmp) * (size_t)n);
	signed char *d = malloc(256 * (size_t)n);
	if (!t || !d) {
		free(t);
		free(d);
		return -1;
	}
	for (int i = 0; i < n; i++) {
		ge_dsm_precomp(&t[i], &p[i]);
		recode(d + 256 * i, s + 32 * i);
	}
	id_p3(out);
	for (int b = 255; b >= 0; b--) {
		dbl_p3(out);
		for (int i = 0; i < n; i++) {
			int v = d[256 * i + b];
			if (v)
				addc(out, &t[i].ca[(v < 0 ? -v : v) / 2], v < 0);
		}
	}
	free(t);
	free(d);
	return 0;
}

/* one sum: over table rows (idx) or over arbitrary points (pts) */
typedef struct {
	int n, rc;
	u8 *s;
	int *idx;
	const ge_cached *tab; /* NULL: the prover's embedded table */
	ge_p3 *pts, out;
	/* fold job: nf points, f_i = sum over j = i mod nf of s_j * row(base + j) */
	int nf, N, base;
	ge_p3 *fold;
} job;
static void *job_run(void *a) {
	job *j = a;
	j->rc  = 0;
	if (j->fold) {
		int k = j->N / j->nf;
		u8 *s = malloc(32 * (size_t)k);
		int *idx = malloc(sizeof(int) * (size_t)k);
		if (!s || !idx)
			j->rc = -1;
		else
			for (int i = 0; i < j->nf; i++) {
				for (int q = 0; q < k; q++) {
					memcpy(s + 32 * q, j->s + 32 * (i + q * j->nf), 32);
					idx[q] = j->base + i + q * j->nf;
				}
				fix_msm(&j->fold[i], k, s, idx, NULL);
			}
		free(s);
		free(idx);
	} else if (j->pts)
		j->rc = straus(&j->out, j->n, j->s, j->pts);
	else
		fix_msm(&j->out, j->n, j->s, j->idx, j->tab);
	return NULL;
}
static int run2(job *a, job *b) {
	pthread_t th;
	int threaded = pthread_create(&th, NULL, job_run, a) == 0;
	if (!threaded)
		job_run(a);
	job_run(b);
	if (threaded)
		pthread_join(th, NULL);
	return a->rc || b->rc;
}

/* length nf at which folding the generators once costs the fewest additions overall */
static int best_fold(int N) {
	long best = -1;
	int at = 1;
	for (int nf = N / 2; nf >= 2; nf /= 2) {
		long c = 2L * N * FW + 2L * nf * 256 + (2L * nf + 2) * 51;
		for (int n = N; n > nf; n /= 2)
			c += 2 * ((N + 2L) * FW + 256);
		for (int n = nf; n > 1; n /= 2)
			c += 2 * (256 + (nf + 2L) * 51);
		if (best < 0 || c < best) {
			best = c;
			at   = nf;
		}
	}
	return at;
}

/* rnd: alpha, (dL, dR) per round, r, s, dl, eta -- the order hlbpp.prove draws them. out: proof_size(m) bytes */
int hl_bpp_prove(int m, const uint64_t *values, const u8 *masks_in, const u8 *rnd, u8 *out) {
	if (m < 1 || m > MAX_M)
		return -1;
	int M = pad_m(m), N = M * NBITS, rc = -1;
	if (!FIX_READY(N))
		return -1;
	size_t S = 32, NN = (size_t)N;
	u8 *masks = calloc((size_t)M, S), *V = calloc((size_t)M, S), *a = calloc(NN, S), *b = calloc(NN, S),
	   *sg = calloc(NN, S), *sh = calloc(NN, S), *ypow = calloc(NN + 2, S), *z2 = calloc((size_t)M, S),
	   *d = calloc(NN, S), *ls = calloc(2 * NN + 2, S), *rs = calloc(NN + 2, S), *ya2 = calloc(NN, S);
	int *li = calloc(2 * NN + 2, sizeof(int)), *rix = calloc(NN + 2, sizeof(int));
	ge_p3 *lp = malloc(sizeof(ge_p3) * (2 * NN + 2)), *rp = malloc(sizeof(ge_p3) * (NN + 2)),
	      *FG = malloc(sizeof(ge_p3) * NN), *FH = malloc(sizeof(ge_p3) * NN);
	transcript t;
	memset(&t, 0, sizeof t);
	if (!masks || !V || !a || !b || !sg || !sh || !ypow || !z2 || !d || !ls || !rs || !ya2 || !li || !rix || !lp ||
	    !rp || !FG || !FH)
		goto done;
	ge_p3 G0, H0, P1, P2;
	p_base(&G0, ONE32);
	dec(&H0, H_BYTES);
	uint64_t vals[MAX_M] = {0};
	for (int j = 0; j < m; j++) {
		vals[j] = values[j];
		memcpy(masks + 32 * j, masks_in + 32 * j, 32);
	}
	for (int j = 0; j < M; j++) { /* V_j = mask*G + v*H */
		u8 vs[32];
		s_u64(vs, vals[j]);
		p_base(&P1, masks + 32 * j);
		p_mul(&P2, vs, &H0);
		add_p3(&P1, &P2);
		enc(V + 32 * j, &P1);
	}
	const u8 *alpha = rnd;
	ge_p3 A;
	p_base(&A, alpha);
	for (int i = 0; i < N; i++) /* aL = bit, aR = bit - 1 */
		if ((vals[i / NBITS] >> (i % NBITS)) & 1)
			addc(&A, fix_row(i), 0);
		else
			addc(&A, fix_row(MAX_N + i), 1);
	u8 y[32], z[32], minus1[32], tt[32], x1[32], x2[32];
	enc(out, &A);
	s_neg(minus1, ONE32);
	tr_init(&t, M, V);
	bpp_setup(&t, out, N, M, y, z, ypow, z2, d);
	for (int i = 0; i < N; i++) {
		int bit = (vals[i / NBITS] >> (i % NBITS)) & 1;
		s_sub(a + 32 * i, bit ? ONE32 : ZERO32, z);
		s_mul(tt, d + 32 * i, ypow + 32 * (N - i));
		s_add(tt, tt, bit ? ZERO32 : minus1);
		s_add(b + 32 * i, tt, z);
		s_set(sg + 32 * i, ONE32);
		s_set(sh + 32 * i, ONE32);
	}
	u8 al[32], acc[32];
	s_set(acc, ZERO32);
	for (int j = 0; j < M; j++) {
		s_mul(tt, z2 + 32 * j, masks + 32 * j);
		s_add(acc, acc, tt);
	}
	s_mul(acc, acc, ypow + 32 * (N + 1));
	s_add(al, alpha, acc);
	int off = 32, n = N, ri = 1, K = N /* generators in use */, folded = 0, nf = best_fold(N);
	while (n > 1) {
		if (n == nf && !folded) { /* from here on use nf + nf folded generators with fresh scalars */
			job jg = {.s = sg, .nf = nf, .N = N, .base = 0, .fold = FG};
			job jh = {.s = sh, .nf = nf, .N = N, .base = MAX_N, .fold = FH};
			if (run2(&jg, &jh))
				goto done;
			folded = 1;
			K      = nf;
			for (int i = 0; i < K; i++) {
				s_set(sg + 32 * i, ONE32);
				s_set(sh + 32 * i, ONE32);
			}
		}
		int n2 = n / 2;
		u8 *a2 = a + 32 * n2, *b2 = b + 32 * n2, yin2[32], cL[32], cR[32], e[32], ei[32];
		const u8 *yn2 = ypow + 32 * n2;
		s_inv(yin2, yn2);
		wip(cL, a, b2, n2, y);
		for (int i = 0; i < n2; i++)
			s_mul(ya2 + 32 * i, yn2, a2 + 32 * i);
		wip(cR, ya2, b, n2, y);
		const u8 *dL = rnd + 32 * ri, *dR = rnd + 32 * (ri + 1);
		ri += 2;
		int nl = 0, nr = 0;
#define PUTL(sc, row, pt) (s_set(ls + 32 * nl, sc), li[nl] = (row), lp[nl] = (pt), nl++)
#define PUTR(sc, row, pt) (s_set(rs + 32 * nr, sc), rix[nr] = (row), rp[nr] = (pt), nr++)
		PUTL(cL, FIX_H, H0);
		PUTL(dL, FIX_G, G0);
		PUTR(cR, FIX_H, H0);
		PUTR(dR, FIX_G, G0);
		for (int j = 0; j < K; j++) {
			int i = j % n;
			if (i < n2) {
				s_mul(tt, ya2 + 32 * i, sg + 32 * j);
				PUTR(tt, j, FG[j]);
				s_mul(tt, b2 + 32 * i, sh + 32 * j);
				PUTL(tt, MAX_N + j, FH[j]);
			} else {
				s_mul(tt, yin2, a + 32 * (i - n2));
				s_mul(tt, tt, sg + 32 * j);
				PUTL(tt, j, FG[j]);
				s_mul(tt, b + 32 * (i - n2), sh + 32 * j);
				PUTR(tt, MAX_N + j, FH[j]);
			}
		}
		job jl = {.n = nl, .s = ls, .idx = li, .pts = folded ? lp : NULL};
		job jr = {.n = nr, .s = rs, .idx = rix, .pts = folded ? rp : NULL};
		if (run2(&jl, &jr))
			goto done;
		enc(out + off, &jl.out);
		enc(out + off + 32, &jr.out);
		tr_challenge(&t, out + off, 32, out + off + 32, 32, e);
		off += 64;
		s_inv(ei, e);
		fold_scalars(sg, sh, K, n, e, yin2);
		u8 eiy[32];
		s_mul(eiy, ei, yn2);
		for (int i = 0; i < n2; i++) {
			s_mul(x1, e, a + 32 * i);
			s_mul(x2, eiy, a2 + 32 * i);
			s_add(a + 32 * i, x1, x2);
			s_mul(x1, ei, b + 32 * i);
			s_mul(x2, e, b2 + 32 * i);
			s_add(b + 32 * i, x1, x2);
		}
		s_mul(x1, dL, e);
		s_mul(x1, x1, e);
		s_mul(x2, dR, ei);
		s_mul(x2, x2, ei);
		s_add(al, al, x1);
		s_add(al, al, x2);
		n = n2;
	}
	const u8 *r = rnd + 32 * ri, *s = rnd + 32 * (ri + 1), *dl = rnd + 32 * (ri + 2), *eta = rnd + 32 * (ri + 3);
	int nl = 0;
	for (int j = 0; j < K; j++) { /* always folded by now (nf >= 2) */
		s_mul(tt, r, sg + 32 * j);
		PUTL(tt, j, FG[j]);
		s_mul(tt, s, sh + 32 * j);
		PUTL(tt, MAX_N + j, FH[j]);
	}
	s_mul(x1, r, y);
	s_mul(x1, x1, b);
	s_mul(x2, s, y);
	s_mul(x2, x2, a);
	s_add(tt, x1, x2);
	PUTL(tt, FIX_H, H0);
	PUTL(dl, FIX_G, G0);
	ge_p3 A1, B;
	if (straus(&A1, nl, ls, lp))
		goto done;
	s_mul(x1, r, y);
	s_mul(x1, x1, s);
	p_mul(&B, x1, &H0);
	p_base(&P1, eta);
	add_p3(&B, &P1);
	enc(out + off, &A1);
	enc(out + off + 32, &B);
	u8 e[32];
	tr_challenge(&t, out + off, 32, out + off + 32, 32, e);
	off += 64;
	s_mul(x1, a, e);
	s_add(out + off, r, x1); /* r1 = r + a0 e */
	s_mul(x1, b, e);
	s_add(out + off + 32, s, x1); /* s1 = s + b0 e */
	s_mul(x1, dl, e);
	s_mul(x2, al, e);
	s_mul(x2, x2, e);
	s_add(x1, x1, x2);
	s_add(out + off + 64, eta, x1); /* d1 = eta + dl e + al e^2 */
	rc = 0;
done:
	free(t.b.p);
	free(masks); free(V); free(a); free(b); free(sg); free(sh); free(ypow); free(z2); free(d);
	free(ls); free(rs); free(ya2); free(li); free(rix); free(lp); free(rp); free(FG); free(FH);
	return rc;
}
#endif
