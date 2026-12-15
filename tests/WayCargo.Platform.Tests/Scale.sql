-- Single-use fixture for a migrated, isolated database with four drivers, one planned trip
-- and a single published listing created through the API. Run inside a transaction.
CREATE TEMP TABLE actors AS
SELECT n, md5('808driver'||n)::uuid driver, md5('808vehicle'||n)::uuid vehicle,
       md5('808trip'||n)::uuid trip, 'r08-'||n||'@example.invalid' email
FROM generate_series(5,10000) n;
INSERT INTO identity.users(id,display_name,status,version,created_at,user_name,normalized_user_name,email,
    normalized_email,email_confirmed,security_stamp,concurrency_stamp,phone_number_confirmed,two_factor_enabled,
    lockout_enabled,access_failed_count)
SELECT driver,'Fixture',u.status,1,now(),a.email,upper(a.email),a.email,upper(a.email),true,
    driver::text,driver::text,false,false,true,0
FROM actors a CROSS JOIN (SELECT status FROM identity.users WHERE id=@driver) u;
INSERT INTO identity.user_roles(user_id,role_id)
SELECT driver,id FROM actors CROSS JOIN identity.roles WHERE name='Driver';
INSERT INTO fleet.vehicles
SELECT vehicle,driver,spec_version,active,body_kind,max_payload_kg,max_gross_kg,tare_kg,interior,exterior,door,
    supports,operating_range,tags FROM actors CROSS JOIN fleet.vehicles WHERE owner_id=@driver AND n<=5000;
INSERT INTO trips.trips(id,driver_id,vehicle_id,version,state,departure,latest_end,plan_version,has_commitments,snapshot)
SELECT trip,driver,vehicle,version,state,departure,latest_end,plan_version,false,
    replace(replace(replace(snapshot::text,id::text,trip::text),vehicle_id::text,vehicle::text),
            driver_id::text,driver::text)::jsonb
FROM actors CROSS JOIN trips.trips WHERE id=@trip AND n<=5000;
INSERT INTO trips.route_plans(trip_id,version,geometry,truck_profile,snapshot)
SELECT trip,version,geometry,truck_profile,snapshot FROM actors CROSS JOIN trips.route_plans WHERE trip_id=@trip AND n<=5000;
INSERT INTO trips.stops
SELECT trip,plan_version,sequence,stop_id,kind,state,order_id,actual_at,location,window_start,window_end,
    service_seconds,arrival,departure FROM actors CROSS JOIN trips.stops WHERE trip_id=@trip AND n<=5000;

CREATE TEMP TABLE freight AS
SELECT n,md5('808cargo'||n)::uuid cid, n<=20000 pub,
    CASE WHEN n<=4 THEN 54+n*0.04 WHEN n<=8 THEN 54+n*0.09 WHEN n<=16 THEN 54+n*0.2
         ELSE 48+((n*808)%1001)/100.0 END lat,
    CASE WHEN n<=16 THEN 101.05 ELSE 35+((n*137)%4000)/100.0 END lon
FROM generate_series(2,100000) n;
INSERT INTO cargo.listings
SELECT cid,owner_id,CASE WHEN pub THEN 2 ELSE 1 END,CASE WHEN pub THEN 'Published' ELSE 'Draft' END,
    title,description,ST_SetSRID(ST_MakePoint(lon,lat),4326),pickup_address,pickup_locality,pickup_time_zone,
    pickup_start,pickup_end,pickup_service_seconds,ST_SetSRID(ST_MakePoint(lon+0.1,lat),4326),
    delivery_address,delivery_locality,delivery_time_zone,delivery_start,delivery_end,delivery_service_seconds,
    price_amount,price_currency,total_mass_kg,total_volume_m3,piece_count,created_at,updated_at,
    CASE WHEN pub THEN published_at END,CASE WHEN pub THEN expires_at END,NULL
FROM freight CROSS JOIN cargo.listings WHERE id=@cargo;
INSERT INTO cargo.items
SELECT md5('808item'||n)::uuid,cid,position,quantity,shape,length_mm,width_mm,height_mm,mass_kg,volume_m3,
    declared_volume_m3,allowed_orientations,stackable,max_top_mass_kg,uniform_mass,min_celsius,max_celsius,
    tags,incompatible_tags,constraints_known,ARRAY[md5('808piece'||n)::uuid]
FROM freight CROSS JOIN cargo.items WHERE cargo_id=@cargo;
INSERT INTO matching.cargo_candidates
SELECT id,version,true,expires_at,pickup_location,delivery_location,total_mass_kg,total_volume_m3,
    pickup_end,delivery_start,800,900,1200,NULL,NULL FROM cargo.listings WHERE state='Published' AND id<>@cargo;
INSERT INTO tracking.samples(trip_id,client_sample_id,recorded_at,received_at,location,accuracy_meters)
SELECT id,md5(id::text||n)::uuid,now()-n*interval '10 seconds',now()-n*interval '10 seconds',
    ST_SetSRID(ST_MakePoint(101+n*0.001,54),4326),5 FROM trips.trips CROSS JOIN generate_series(1,200) n;
ANALYZE matching.cargo_candidates;
ANALYZE tracking.samples;
ANALYZE cargo.listings;
ANALYZE cargo.items;
