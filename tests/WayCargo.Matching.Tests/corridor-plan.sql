-- Run with psql against a PostGIS database after the Matching migration.
-- Copy the production column types, partial GiST indexes and B-tree indexes.
BEGIN;
CREATE TEMP TABLE candidate_benchmark (LIKE matching.cargo_candidates INCLUDING ALL) ON COMMIT DROP;
INSERT INTO candidate_benchmark(cargo_id,version,published,expires_at,pickup,dropoff,mass_kg,volume_m3,
    pickup_end,delivery_start,short_side,middle_side,long_side)
SELECT md5(i::text)::uuid, 1, i % 5 = 0, '2100-01-01',
    ST_SetSRID(ST_MakePoint(x,y),4326)::geography, ST_SetSRID(ST_MakePoint(x+0.02,y),4326)::geography,
    100, 1, '2031-01-01 09:00Z'::timestamptz + i * interval '1 second','2031-01-01 10:00Z',1000,1000,1000
FROM generate_series(1,100000) AS i
CROSS JOIN LATERAL (SELECT CASE WHEN i % 1000 = 0 THEN 37.01 ELSE 55.0 + (i % 400)/100.0 END AS x,
    CASE WHEN i % 1000 = 0 THEN 55.0 ELSE 61.0 + (i % 300)/100.0 END AS y) AS location;
ANALYZE candidate_benchmark;
PREPARE corridor AS SELECT cargo_id,pickup_end FROM candidate_benchmark
WHERE published AND expires_at > statement_timestamp() AND mass_kg <= 1000 AND volume_m3 <= 12
    AND pickup_end >= '2031-01-01 08:00Z' AND delivery_start <= '2031-01-01 16:00Z'
    AND (short_side IS NULL OR short_side <= 1000) AND (middle_side IS NULL OR middle_side <= 3000)
    AND (long_side IS NULL OR long_side <= 4000)
    AND ST_DWithin(pickup,'SRID=4326;MULTILINESTRING((37 55,37.04 55))'::geography,25000)
    AND ST_DWithin(dropoff,'SRID=4326;MULTILINESTRING((37 55,37.04 55))'::geography,25000)
ORDER BY pickup_end,cargo_id LIMIT 201;
-- Warm the table/index pages and PostGIS distance functions, then record the second execution.
EXPLAIN (ANALYZE, BUFFERS) EXECUTE corridor;
EXPLAIN (ANALYZE, BUFFERS) EXECUTE corridor;
DEALLOCATE corridor;
ROLLBACK;
