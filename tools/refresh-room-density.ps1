param([switch]$Routing, [switch]$Forecast, [switch]$AllBusy)

if (($Forecast -and $Routing) -or ($AllBusy -and ($Routing -or $Forecast))) { throw 'Choose a single demo mode.' }

$connection=(dotnet user-secrets list --id smgs-api-local-development | Where-Object { $_ -like 'ConnectionStrings:DefaultConnection = *' } | Select-Object -First 1) -replace '^ConnectionStrings:DefaultConnection = ',''
$b=[System.Data.Common.DbConnectionStringBuilder]::new()
$b.set_ConnectionString($connection)
if($b['Host'] -notin @('localhost','127.0.0.1') -or $b['Database'] -ne 'smgs_db'){throw 'Expected local smgs_db'}
$previousPassword=$env:PGPASSWORD
$pg='C:/Program Files/PostgreSQL/18/bin/psql.exe'
$opts=@('-X','-w','-h',$b['Host'],'-U',$b['Username'],'-d',$b['Database'],'-v','ON_ERROR_STOP=1')
try {
    $env:PGPASSWORD=$b['Password']
@'
BEGIN;
DO $$
BEGIN
    IF (SELECT count(DISTINCT (z->>'GalleryId')::int) FROM indoor_maps i
        CROSS JOIN LATERAL jsonb_array_elements(nullif(i."PublishedJson"->'RoomZones','null')) z
        WHERE i."MuseumId"=1 AND (z->>'GalleryId')::int IN (1,5,7)) <> 3 THEN
        RAISE EXCEPTION 'Expected published rooms 1, 5 and 7 in local museum 1';
    END IF;
END $$;
\if :allbusy
DO $$
DECLARE
    demo integer;
    version_id integer;
    owner_id uuid;
    title_text text := U&'[DEMO] Tour 2 t\1EA7ng - \0110i\1EC1u ph\1ED1i';
BEGIN
    IF (SELECT count(DISTINCT a."Id") FROM indoor_maps i,
        LATERAL jsonb_array_elements(i."PublishedJson"->'Markers') m
        JOIN artifacts a ON a."Id"=(m->>'ArtifactId')::int
        WHERE i."MuseumId"=1 AND a."MuseumId"=1 AND a."IsActive"
        AND (m->>'IsActive')::boolean AND (m->>'IsDestination')::boolean AND m->>'NodeId' IS NOT NULL
        AND (a."Id",a."GalleryId") IN ((1,1),(4,7),(3,1))) <> 3 THEN
        RAISE EXCEPTION 'Missing demo tour markers';
    END IF;
    SELECT "Id" INTO demo FROM tours WHERE "MuseumId"=1 AND "Title"=title_text;
    IF demo IS NULL THEN
        INSERT INTO "Users" ("Id","FullName","UserName","NormalizedUserName","IsActive","CreatedAt",
            "EmailConfirmed","PhoneNumberConfirmed","TwoFactorEnabled","LockoutEnabled","AccessFailedCount")
        VALUES (gen_random_uuid(),'Local density fixture','density-demo-1','DENSITY-DEMO-1',false,now(),
            false,false,false,false,0) ON CONFLICT ("NormalizedUserName") DO NOTHING;
        SELECT "Id" INTO STRICT owner_id FROM "Users" WHERE "UserName"='density-demo-1'
            AND "FullName"='Local density fixture' AND NOT "IsActive";
        INSERT INTO tours ("MuseumId","CreatedBy","Title","Description","EstimatedMinutes","Status","Revision","CreatedAt","OperationalStatus")
        VALUES (1,owner_id,title_text,'Local crowd routing demo',15,'published',1,now(),'active') RETURNING "Id" INTO demo;
        INSERT INTO tour_versions ("TourId","VersionNo","Title","Description","EstimatedMinutes","Status","PublicAt","CreatedBy","CreatedAt")
        VALUES (demo,1,title_text,'Local crowd routing demo',15,'approved',now(),owner_id,now()) RETURNING "Id" INTO version_id;
        INSERT INTO tour_items ("TourId","ArtifactId","OrderNo") VALUES (demo,1,1),(demo,4,2),(demo,3,3);
        INSERT INTO tour_version_items ("TourVersionId","ArtifactId","OrderNo") VALUES (version_id,1,1),(version_id,4,2),(version_id,3,3);
    END IF;
END $$;
\else
DELETE FROM room_confirmations c USING "Users" u WHERE u."Id"=c.user_id AND c.museum_id=1
    AND u."FullName"='Local density fixture' AND NOT u."IsActive" AND u."UserName" IN ('density-demo-28','density-demo-29','density-demo-30');
\endif
WITH sample AS (
    SELECT n, 'density-demo-' || n AS login FROM generate_series(1,CASE WHEN :'allbusy'::boolean THEN 30 ELSE 27 END) n
), visitors AS (
    INSERT INTO "Users" ("Id","FullName","UserName","NormalizedUserName","IsActive","CreatedAt",
        "EmailConfirmed","PhoneNumberConfirmed","TwoFactorEnabled","LockoutEnabled","AccessFailedCount")
    SELECT gen_random_uuid(), 'Local density fixture', login, upper(login), false, now(),
        false,false,false,false,0 FROM sample
    ON CONFLICT ("NormalizedUserName") DO UPDATE SET "FullName"=excluded."FullName"
    WHERE "Users"."FullName"='Local density fixture' AND NOT "Users"."IsActive" AND "Users"."PasswordHash" IS NULL
    RETURNING "Id","UserName"
)
INSERT INTO room_confirmations(user_id,museum_id,gallery_id,observed_at)
SELECT "Id",1, CASE WHEN :'allbusy'::boolean THEN CASE WHEN n<=12 THEN 1 ELSE 7 END
    WHEN n<=3 THEN :quiet WHEN n<=15 THEN :busy ELSE :moderate END,
    now() - CASE WHEN :'allbusy'::boolean THEN CASE WHEN n<=12 THEN interval '3 minutes' ELSE interval '1 minute' END
    WHEN n<=3 THEN interval '7 minutes' WHEN n<=15 THEN interval '3 minutes' ELSE interval '5 minutes' END
FROM visitors JOIN sample ON login="UserName"
ON CONFLICT(user_id) DO UPDATE SET museum_id=excluded.museum_id, gallery_id=excluded.gallery_id, observed_at=excluded.observed_at;
SELECT to_regclass('room_intents') IS NOT NULL AS supports_intents \gset
\if :supports_intents
DELETE FROM room_intents i USING "Users" u
WHERE i.museum_id=1 AND i.user_id=u."Id" AND u."FullName"='Local density fixture'
    AND NOT u."IsActive" AND u."UserName" IN ('density-demo-4','density-demo-5');
\if :forecast
INSERT INTO room_intents(user_id,museum_id,gallery_id,token,started_at)
SELECT "Id",1,7,gen_random_uuid(),now()-interval '2 minutes'
FROM "Users" WHERE "FullName"='Local density fixture' AND NOT "IsActive"
    AND "UserName" IN ('density-demo-4','density-demo-5');
\endif
\endif
SELECT g."Name",count(*) AS signals,round(sum(case when now()-observed_at < interval '5 minutes' then 1
    when now()-observed_at < interval '7 minutes' then 0.75 else 0.5 end)) AS estimate
FROM room_confirmations c JOIN galleries g ON g."Id"=c.gallery_id JOIN "Users" u ON u."Id"=c.user_id
WHERE u."FullName"='Local density fixture' AND c.museum_id=1 AND observed_at=now()-CASE
    WHEN :'allbusy'::boolean THEN CASE gallery_id WHEN 1 THEN interval '3 minutes' ELSE interval '1 minute' END
    WHEN gallery_id=:quiet THEN interval '7 minutes' WHEN gallery_id=:busy THEN interval '3 minutes' ELSE interval '5 minutes' END
GROUP BY g."Name";
COMMIT;
'@ | & $pg @opts -v "busy=$(if ($Forecast) {1} elseif ($Routing) {7} else {5})" -v "moderate=$(if ($Routing) {5} else {7})" -v "quiet=$(if ($Forecast) {5} else {1})" -v "forecast=$Forecast" -v "allbusy=$AllBusy"
    if ($LASTEXITCODE -ne 0) { throw 'Could not refresh local room density.' }
} finally {
    $env:PGPASSWORD=$previousPassword
}
