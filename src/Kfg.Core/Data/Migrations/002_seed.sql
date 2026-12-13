-- Static configuration and the 13 monitored routes (same values as the
-- Laravel KfgSeeder). Secrets and ntfy settings are written from the
-- environment at startup by KfgSeeder.
insert into kfg_config (key, value, is_secret) values
  ('URL_TRIP_UPDATES',      'https://go.bkk.hu/api/query/v1/ws/gtfs-rt/full/TripUpdates.pb', false),
  ('URL_VEHICLE_POSITIONS', 'https://go.bkk.hu/api/query/v1/ws/gtfs-rt/full/VehiclePositions.pb', false),
  ('URL_ALERTS',            'https://go.bkk.hu/api/query/v1/ws/gtfs-rt/full/Alerts.pb', false),
  ('URL_GTFS_ZIP',          'https://go.bkk.hu/api/static/v1/public-gtfs/budapest_gtfs.zip', false),
  ('API_KEY_PARAM',         'key', false)
on conflict (key) do nothing;

insert into kfg_chosen_route (route_short_name, note) values
  ('1',   'villamos, Vizivaros - Belvaros, suru forgalom'),
  ('2',   'villamos, Jozsefvaros - Koebanya, hosszu varosi szakasz'),
  ('4-6', 'villamos, SURU kozos palya - a kovetesi ido vizsgalati vonala'),
  ('4',   'villamos (4-6 kozos palya), betetjarat'),
  ('6',   'villamos (4-6 kozos palya), betetjarat'),
  ('47',  'villamos, budai oldal, Deak ter - buda'),
  ('51',  'villamos, Csepel - Pesterzsebet, Duna-tuli szakasz'),
  ('7',   'busz, Nagykorut, a legforgalmasabb buszvonal'),
  ('8E',  'busz, Keleti - Kelenfold, E-jelzes (csucsidoben suru)'),
  ('105', 'busz, Belvaros - Apadhid, atos szakaszok'),
  ('70',  'trolibusz, Kossuth Lajos utca - Zuglo'),
  ('72',  'trolibusz, Zugloi korut'),
  ('79',  'trolibusz, Del-Pest osszekoto')
on conflict (route_short_name) do nothing;
