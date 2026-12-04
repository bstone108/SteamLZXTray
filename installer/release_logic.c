#define _CRT_SECURE_NO_WARNINGS
#include "release_logic.h"
#include <ctype.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

int ci_equal(const char *a, const char *b)
{
    for (; *a && *b; a++, b++)
        if (tolower((unsigned char)*a) != tolower((unsigned char)*b)) return 0;
    return *a == *b;
}

/* ---------------- versions ---------------- */

ver_t parse_ver(const char *s)
{
    ver_t v = { {0, 0, 0, 0}, 0 };
    if (!s) return v;
    while (*s == ' ' || *s == '\t') s++;
    if (*s == 'v' || *s == 'V') s++;
    for (const char *q = s; *q; q++) /* reject - or + prerelease marks */
        if (*q == '-' || *q == '+') return v;
    int n[4] = {0};
    const char *p = s;
    for (int i = 0; i < 4; i++)
    {
        if (!isdigit((unsigned char)*p)) return v;
        long x = 0;
        while (isdigit((unsigned char)*p))
        {
            x = x * 10 + (*p - '0');
            if (x > 65535) return v; /* a Win32 file version part is 16 bits */
            p++;
        }
        n[i] = (int)x;
        if (i < 3)
        {
            if (*p != '.') return v;
            p++;
        }
    }
    if (*p != 0 && *p != ' ' && *p != '\r' && *p != '\n' && *p != '\t') return v;
    memcpy(v.n, n, sizeof(n));
    v.ok = 1;
    return v;
}

int cmp_ver(const ver_t *a, const ver_t *b)
{
    if (!a || !a->ok) return -1;
    if (!b || !b->ok) return 1;
    for (int i = 0; i < 4; i++)
    {
        if (a->n[i] < b->n[i]) return -1;
        if (a->n[i] > b->n[i]) return 1;
    }
    return 0;
}

void format_ver(const ver_t *v, char *out, size_t cap)
{
    if (!v || !v->ok) { snprintf(out, cap, "0.0.0.0"); return; }
    snprintf(out, cap, "%d.%02d.%02d.%02d", v->n[0], v->n[1], v->n[2], v->n[3]);
}

/* ---------------- SHA256SUMS ---------------- */

int hex_eq(const char *a, const char *b)
{
    if (!a || !b || strlen(a) != 64 || strlen(b) != 64) return 0;
    for (int i = 0; i < 64; i++)
        if (tolower((unsigned char)a[i]) != tolower((unsigned char)b[i])) return 0;
    return 1;
}

int hash_of_sums(const char *sums, const char *fileName, char out[65])
{
    out[0] = 0;
    const char *p = sums;
    while (*p)
    {
        const char *eol = p;
        while (*eol && *eol != '\n' && *eol != '\r') eol++;
        while (*p == ' ' || *p == '\t') p++;
        if (p < eol && *p != '#')
        {
            char hash[65] = {0}, name[256] = {0};
            int hi = 0;
            while (p < eol && *p != ' ' && *p != '\t' && hi < 64) hash[hi++] = *p++;
            int hashEnds = (p == eol || *p == ' ' || *p == '\t');
            while (p < eol && (*p == ' ' || *p == '\t')) p++;
            if (p < eol && *p == '*') p++;
            const char *q = eol; /* file name after an optional path */
            while (q > p && q[-1] != '/' && q[-1] != '\\') q--;
            size_t nl = (size_t)(eol - q);
            if (nl >= sizeof(name)) nl = sizeof(name) - 1;
            memcpy(name, q, nl);
            while (nl > 0 && (name[nl - 1] == ' ' || name[nl - 1] == '\t')) name[--nl] = 0;
            if (hi == 64 && hashEnds && ci_equal(name, fileName))
            {
                memcpy(out, hash, 65);
                return 1;
            }
        }
        p = eol;
        while (*p == '\r' || *p == '\n') p++;
    }
    return 0;
}

/* ---------------- Link header ---------------- */

int next_page_url_utf8(const char *link, char *out, size_t cap)
{
    out[0] = 0;
    if (!link) return 0;
    const char *p = link;
    while (*p)
    {
        const char *comma = strchr(p, ',');
        size_t n = comma ? (size_t)(comma - p) : strlen(p);
        char part[2048];
        if (n >= sizeof(part)) n = sizeof(part) - 1;
        memcpy(part, p, n);
        part[n] = 0;
        if (strstr(part, "rel=\"next\"") || strstr(part, "rel=next") || strstr(part, "rel='next'"))
        {
            const char *lt = strchr(part, '<'), *gt = lt ? strchr(lt, '>') : NULL;
            if (lt && gt && gt > lt + 1)
            {
                size_t ul = (size_t)(gt - lt - 1);
                if (ul >= cap) return 0;
                memcpy(out, lt + 1, ul);
                out[ul] = 0;
                return 1;
            }
        }
        p = comma ? comma + 1 : p + n;
    }
    return 0;
}

/* ---------------- JSON (just enough for /releases) ---------------- */

static const char *skip_ws(const char *p)
{
    while (*p == ' ' || *p == '\t' || *p == '\r' || *p == '\n') p++;
    return p;
}

static const char *skip_string(const char *p)
{
    if (*p != '"') return p;
    p++;
    while (*p && *p != '"')
        p += (*p == '\\' && p[1]) ? 2 : 1;
    if (*p == '"') p++;
    return p;
}

static const char *skip_value(const char *p)
{
    p = skip_ws(p);
    if (*p == '"') return skip_string(p);
    if (*p == '{' || *p == '[')
    {
        int d = 1;
        p++;
        while (*p && d)
        {
            if (*p == '"') { p = skip_string(p); continue; }
            if (*p == '{' || *p == '[') d++;
            else if (*p == '}' || *p == ']') d--;
            p++;
        }
        return p;
    }
    while (*p && *p != ',' && *p != '}' && *p != ']' && *p != ' ' && *p != '\n' && *p != '\r' && *p != '\t') p++;
    return p;
}

static int parse_json_string(const char **pp, char *out, size_t cap)
{
    const char *p = skip_ws(*pp);
    if (*p != '"') return 0;
    p++;
    size_t n = 0;
    while (*p && *p != '"')
    {
        char c;
        if (*p == '\\' && p[1])
        {
            p++;
            switch (*p)
            {
            case 'n': c = '\n'; p++; break;
            case 'r': c = '\r'; p++; break;
            case 't': c = '\t'; p++; break;
            case 'u':
                p++;
                for (int i = 0; i < 4 && *p; i++) p++;
                c = '?';
                break;
            default: c = *p++; break;
            }
        }
        else c = *p++;
        if (n + 1 < cap) out[n++] = c;
    }
    if (*p != '"') return 0;
    out[n] = 0;
    *pp = p + 1;
    return 1;
}

/* Value of a top-level key of the object at obj (nested objects are skipped, not searched). */
static int json_find_key(const char *obj, const char *key, const char **val)
{
    const char *p = skip_ws(obj);
    if (*p != '{') return 0;
    p++;
    while (*p && *p != '}')
    {
        p = skip_ws(p);
        char name[128];
        if (!parse_json_string(&p, name, sizeof(name))) return 0;
        p = skip_ws(p);
        if (*p != ':') return 0;
        p = skip_ws(p + 1);
        if (strcmp(name, key) == 0) { *val = p; return 1; }
        p = skip_ws(skip_value(p));
        if (*p == ',') p++;
    }
    return 0;
}

static int json_true_at(const char *p)
{
    p = skip_ws(p);
    return strncmp(p, "true", 4) == 0;
}

int is_known_asset(const char *name)
{
    return ci_equal(name, INSTALLER) || ci_equal(name, WITH_EXE) || ci_equal(name, NO_EXE) || ci_equal(name, SUMS_NAME);
}

static int parse_release_obj(const char *obj, release_t *r)
{
    memset(r, 0, sizeof(*r));
    const char *v;
    if (json_find_key(obj, "tag_name", &v))
    {
        const char *p = v;
        parse_json_string(&p, r->tag, sizeof(r->tag));
        r->ver = parse_ver(r->tag);
    }
    if (json_find_key(obj, "draft", &v)) r->draft = json_true_at(v);
    if (json_find_key(obj, "prerelease", &v)) r->pre = json_true_at(v);
    if (json_find_key(obj, "assets", &v))
    {
        const char *p = skip_ws(v);
        if (*p != '[') return r->tag[0] != 0;
        p++;
        for (;;)
        {
            p = skip_ws(p);
            if (*p != '{') break;
            const char *start = p;
            p = skip_value(p);
            char name[128] = {0}, url[1024] = {0};
            const char *av, *q;
            if (json_find_key(start, "name", &av)) { q = av; parse_json_string(&q, name, sizeof(name)); }
            /* Unknown names are ignored, so a release with many other assets can't push the known ones out. */
            if (name[0] && is_known_asset(name) && r->nassets < MAX_KNOWN_ASSETS)
            {
                if (json_find_key(start, "browser_download_url", &av)) { q = av; parse_json_string(&q, url, sizeof(url)); }
                if (url[0])
                {
                    memcpy(r->assets[r->nassets].name, name, sizeof(name));
                    memcpy(r->assets[r->nassets].url, url, sizeof(url));
                    r->nassets++;
                }
            }
            p = skip_ws(p);
            if (*p == ',') p++;
        }
    }
    return r->tag[0] != 0;
}

int parse_page(const char *json, release_t **list, int *count, int *cap)
{
    const char *p = skip_ws(json);
    if (*p != '[') return 0;
    p++;
    for (;;)
    {
        p = skip_ws(p);
        if (*p != '{') break;
        const char *start = p;
        p = skip_value(p);
        release_t r;
        if (parse_release_obj(start, &r))
        {
            if (*count >= *cap)
            {
                int nc = *cap ? *cap * 2 : 16;
                release_t *nb = (release_t *)realloc(*list, (size_t)nc * sizeof(release_t));
                if (!nb) return 0;
                *list = nb;
                *cap = nc;
            }
            (*list)[(*count)++] = r;
        }
        p = skip_ws(p);
        if (*p == ',') p++;
    }
    return 1;
}

int asset_url(const release_t *r, const char *name, char *url, size_t cap)
{
    for (int i = 0; i < r->nassets; i++)
        if (ci_equal(r->assets[i].name, name))
        {
            if (url && cap) { strncpy(url, r->assets[i].url, cap - 1); url[cap - 1] = 0; }
            return 1;
        }
    return 0;
}

/* ---------------- flavor stamp ---------------- */

int flavor_from_stamp(const char *comments)
{
    if (!comments) return FLAVOR_UNKNOWN;
    const char *p = comments;
    for (const char *q = comments; *q; q++)
        if (strncmp(q, "flavor=", 7) == 0 || strncmp(q, "FLAVOR=", 7) == 0) { p = q + 7; break; }
    while (*p == ' ' || *p == '\t') p++;
    char tok[64];
    size_t n = 0;
    while (p[n] && p[n] != ' ' && p[n] != ';' && p[n] != ',' && p[n] != '\t' && p[n] != '\r' && p[n] != '\n' && n < sizeof(tok) - 1)
    {
        tok[n] = p[n];
        n++;
    }
    tok[n] = 0;
    /* Same aliases as Flavors.IsFrameworkStamp / IsSelfContainedStamp in the app. */
    if (ci_equal(tok, "noframework") || ci_equal(tok, "framework") || ci_equal(tok, "framework-dependent")) return FLAVOR_LITE;
    if (ci_equal(tok, "withframework") || ci_equal(tok, "selfcontained")) return FLAVOR_FULL;
    return FLAVOR_UNKNOWN;
}

/* ---------------- candidates ---------------- */

static int usable(const release_t *r)
{
    return !r->draft && !r->pre && r->ver.ok && asset_url(r, SUMS_NAME, NULL, 0);
}

static int newer_than(const release_t *r, const ver_t *v) { return !v || !v->ok || cmp_ver(&r->ver, v) > 0; }

/* Appends releases passing want() in newest-first order (selection sort over the list; lists are small). */
static int append_newest_first(const release_t *list, int n, candidate_t *out, int count, int cap, const char *exe,
                               int installer, int (*want)(const release_t *, const void *), const void *ctx)
{
    unsigned char *taken = (unsigned char *)calloc((size_t)(n > 0 ? n : 1), 1);
    if (!taken) return count;
    while (count < cap)
    {
        int best = -1;
        for (int i = 0; i < n; i++)
        {
            if (taken[i] || !want(&list[i], ctx)) continue;
            if (best < 0 || cmp_ver(&list[i].ver, &list[best].ver) > 0) best = i;
        }
        if (best < 0) break;
        taken[best] = 1;
        int dup = 0; /* the same version listed twice: keep the first one */
        for (int k = 0; k < count; k++)
            if (out[k].installer == installer && cmp_ver(&out[k].rel->ver, &list[best].ver) == 0) dup = 1;
        if (dup) continue;
        out[count].rel = &list[best];
        out[count].exe = exe;
        out[count].installer = installer;
        count++;
    }
    free(taken);
    return count;
}

typedef struct { const ver_t *self, *installed; const char *exe; } want_ctx;

static int want_other_flavor(const release_t *r, const void *c)
{
    const want_ctx *w = (const want_ctx *)c;
    return usable(r) && cmp_ver(&r->ver, w->self) != 0 && newer_than(r, w->installed) && asset_url(r, w->exe, NULL, 0);
}

static int want_newer_installer(const release_t *r, const void *c)
{
    const want_ctx *w = (const want_ctx *)c;
    return usable(r) && cmp_ver(&r->ver, w->self) > 0 && newer_than(r, w->installed) && asset_url(r, INSTALLER, NULL, 0);
}

int build_candidates(const release_t *list, int n, const ver_t *self, const ver_t *installed, int lite,
                     candidate_t *out, int cap)
{
    const char *exe = lite ? NO_EXE : WITH_EXE;
    int count = 0;
    for (int i = 0; i < n && count < cap; i++)
    {
        const release_t *r = &list[i];
        if (usable(r) && cmp_ver(&r->ver, self) == 0 && newer_than(r, installed) && asset_url(r, exe, NULL, 0))
        {
            out[count].rel = r;
            out[count].exe = exe;
            out[count].installer = 0;
            count++;
            break;
        }
    }
    want_ctx w = { self, installed, exe };
    count = append_newest_first(list, n, out, count, cap, exe, 0, want_other_flavor, &w);
    count = append_newest_first(list, n, out, count, cap, INSTALLER, 1, want_newer_installer, &w);
    return count;
}
