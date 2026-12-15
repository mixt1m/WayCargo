-- Run with psql against a PostGIS database after the Matching migration.
-- Every radius uses the same seed, data and indexes copied from the production projection.
\set seed 707
BEGIN;
CREATE TEMP TABLE candidate_benchmark (LIKE matching.cargo_candidates INCLUDING ALL) ON COMMIT DROP;
INSERT INTO candidate_benchmark(cargo_id,version,published,expires_at,pickup,dropoff,mass_kg,volume_m3,
    pickup_end,delivery_start,short_side,middle_side,long_side)
SELECT md5(i::text)::uuid, 1, i % 5 = 0, '2100-01-01',
    ST_Project('SRID=4326;POINT(37 55)'::geography, distance, azimuth),
    ST_Project('SRID=4326;POINT(37.04 55)'::geography, distance, azimuth),
    100, 1, '2031-01-01 09:00Z'::timestamptz + i * interval '1 second','2031-01-01 10:00Z',1000,1000,1000
FROM generate_series(1,100000) AS i
CROSS JOIN LATERAL (SELECT mod(i::bigint * 48271 + :seed, 850000)::double precision AS distance,
    radians(mod(i::bigint * 16807 + :seed, 3600) / 10.0) AS azimuth) AS location;
ANALYZE candidate_benchmark;
SET LOCAL plan_cache_mode = force_custom_plan;
CREATE FUNCTION pg_temp.spatial_candidates(double precision)
RETURNS TABLE(cargo_id uuid, pickup_end timestamptz) LANGUAGE sql STABLE AS $$
SELECT cargo_id,pickup_end FROM candidate_benchmark
WHERE published AND expires_at > statement_timestamp() AND mass_kg <= 1000 AND volume_m3 <= 12
    AND pickup_end >= '2031-01-01 08:00Z' AND delivery_start <= '2031-01-01 16:00Z'
    AND (short_side IS NULL OR short_side <= 1000) AND (middle_side IS NULL OR middle_side <= 3000)
    AND (long_side IS NULL OR long_side <= 4000)
    AND ST_DWithin(pickup,'SRID=4326;MULTILINESTRING((37 55,37.04 55))'::geography,$1)
    AND ST_DWithin(dropoff,'SRID=4326;MULTILINESTRING((37 55,37.04 55))'::geography,$1)
$$;
PREPARE corridor_page(double precision) AS
SELECT * FROM pg_temp.spatial_candidates($1) ORDER BY pickup_end,cargo_id LIMIT 201;
PREPARE corridor_count(double precision) AS SELECT count(*) FROM pg_temp.spatial_candidates($1);
PREPARE corridor_ordered(double precision, timestamptz, uuid) AS
WITH remaining AS NOT MATERIALIZED (
    SELECT cargo_id,pickup_end,pickup,dropoff,
           (expires_at > statement_timestamp() AND mass_kg <= 1000 AND volume_m3 <= 12
            AND delivery_start <= '2031-01-01 16:00Z'
            AND (short_side IS NULL OR short_side <= 1000) AND (middle_side IS NULL OR middle_side <= 3000)
            AND (long_side IS NULL OR long_side <= 4000)) AS eligible
    FROM candidate_benchmark
    WHERE published AND pickup_end >= '2031-01-01 08:00Z'
      AND ($2 IS NULL OR (pickup_end,cargo_id) > ($2,$3))
), head AS MATERIALIZED (
    SELECT * FROM remaining ORDER BY pickup_end,cargo_id LIMIT 804
), head_matches AS MATERIALIZED (
    SELECT cargo_id,pickup_end FROM head
    WHERE eligible AND ST_DWithin(pickup,'SRID=4326;MULTILINESTRING((37 55,37.04 55))'::geography,$1)
      AND ST_DWithin(dropoff,'SRID=4326;MULTILINESTRING((37 55,37.04 55))'::geography,$1)
    ORDER BY pickup_end,cargo_id LIMIT 201
)
SELECT * FROM head_matches
UNION ALL
(SELECT cargo_id,pickup_end FROM remaining
 WHERE eligible AND (SELECT count(*) FROM head_matches) < 201 AND (SELECT count(*) FROM head) = 804
   AND (pickup_end,cargo_id) >
       (SELECT pickup_end,cargo_id FROM head ORDER BY pickup_end DESC,cargo_id DESC LIMIT 1)
   AND ST_DWithin(pickup,'SRID=4326;MULTILINESTRING((37 55,37.04 55))'::geography,$1)
   AND ST_DWithin(dropoff,'SRID=4326;MULTILINESTRING((37 55,37.04 55))'::geography,$1)
 ORDER BY pickup_end,cargo_id LIMIT 201)
ORDER BY pickup_end,cargo_id LIMIT 201;
PREPARE corridor_next(double precision, timestamptz, uuid) AS
SELECT * FROM pg_temp.spatial_candidates($1)
WHERE (pickup_end,cargo_id) > ($2,$3) ORDER BY pickup_end,cargo_id LIMIT 201;
\timing on
\echo Radius 25 km
EXPLAIN (ANALYZE, BUFFERS) EXECUTE corridor_page(25000);
EXPLAIN (ANALYZE, BUFFERS) EXECUTE corridor_page(25000);
EXECUTE corridor_count(25000);
\echo Radius 100 km
EXPLAIN (ANALYZE, BUFFERS) EXECUTE corridor_page(100000);
EXPLAIN (ANALYZE, BUFFERS) EXECUTE corridor_page(100000);
EXECUTE corridor_count(100000);
\echo Radius 500 km
EXPLAIN (ANALYZE, BUFFERS) EXECUTE corridor_page(500000);
EXPLAIN (ANALYZE, BUFFERS) EXECUTE corridor_page(500000);
EXECUTE corridor_count(500000);
\echo R07.1 plans
EXPLAIN (ANALYZE, BUFFERS) EXECUTE corridor_ordered(25000,NULL,NULL);
EXPLAIN (ANALYZE, BUFFERS) EXECUTE corridor_ordered(100000,NULL,NULL);
EXPLAIN (ANALYZE, BUFFERS) EXECUTE corridor_ordered(500000,NULL,NULL);
EXPLAIN (ANALYZE, BUFFERS) EXECUTE corridor_ordered(500000,'2031-01-01 20:00Z','00000000-0000-0000-0000-000000000000');
CREATE TEMP TABLE corridor_timings(radius integer, query text, duration_ms double precision) ON COMMIT DROP;
DO $$
DECLARE
    radius integer;
    started timestamptz;
    baseline jsonb;
    optimized jsonb;
    entry record;
    query text;
    queries text[];
    names text[] := ARRAY['before first','after first','before cursor','after cursor'];
    cursor_args text := $args$,'2031-01-01 20:00Z','00000000-0000-0000-0000-000000000000'$args$;
BEGIN
    FOREACH radius IN ARRAY ARRAY[25000,100000,500000]
    LOOP
        queries := ARRAY[format('EXECUTE corridor_page(%s)', radius),
            format('EXECUTE corridor_ordered(%s,NULL,NULL)', radius),
            format('EXECUTE corridor_next(%s%s)', radius, cursor_args),
            format('EXECUTE corridor_ordered(%s%s)', radius, cursor_args)];
        -- Compare the returned row and order for both the first page and a later keyset page.
        FOR compared IN 1..3 BY 2 LOOP
            baseline := '[]'::jsonb;
            optimized := '[]'::jsonb;
            FOR entry IN EXECUTE queries[compared] LOOP
                baseline := baseline || to_jsonb(entry);
            END LOOP;
            FOR entry IN EXECUTE queries[compared + 1] LOOP
                optimized := optimized || to_jsonb(entry);
            END LOOP;
            IF baseline <> optimized THEN
                RAISE EXCEPTION 'Pages differ for radius % and query %', radius, names[compared];
            END IF;
        END LOOP;
        FOR sample IN 1..30 LOOP
            FOR measured IN 1..4 LOOP
                query := queries[measured];
                started := clock_timestamp();
                EXECUTE query;
                INSERT INTO corridor_timings VALUES
                    (radius, names[measured], 1000 * extract(epoch FROM clock_timestamp() - started));
            END LOOP;
        END LOOP;
    END LOOP;
END
$$;
SELECT radius, query, count(*) AS samples,
    percentile_cont(ARRAY[0.5,0.95,0.99]) WITHIN GROUP (ORDER BY duration_ms) AS p50_p95_p99_ms
FROM corridor_timings GROUP BY radius, query ORDER BY radius, query;
\echo R07 keyset plan at 500 km
EXPLAIN (ANALYZE, BUFFERS) EXECUTE corridor_next(500000,'2031-01-01 20:00Z','00000000-0000-0000-0000-000000000000');
ROLLBACK;
