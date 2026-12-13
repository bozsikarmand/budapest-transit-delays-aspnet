-- Késésfigyelő / Budapest Transit Delays – PostgreSQL schema.
-- Table and column names match the Laravel implementation, so data can be
-- compared or copied between the two. All timestamps are UTC (timestamptz);
-- nap/ora (day/hour) columns follow the Europe/Budapest calendar.

create table kfg_rt_raw (
  raw_id          bigserial primary key,
  feed_type       varchar(20) not null,
  fetched_at      timestamptz not null default now(),
  http_status     int,
  feed_timestamp  bigint,
  payload         bytea,
  payload_bytes   int,
  error_msg       text,
  parse_status    varchar(10) not null default 'NEW',
  parsed_at       timestamptz,
  entities_count  int,
  skipped_count   int
);
create index kfg_rt_raw_ix1 on kfg_rt_raw (parse_status, feed_type, raw_id);
create index kfg_rt_raw_ix2 on kfg_rt_raw (feed_type, fetched_at);
create unique index kfg_rt_raw_uq on kfg_rt_raw (feed_type, feed_timestamp)
  where parse_status in ('NEW','OK') and feed_timestamp is not null;

create table kfg_config (
  key         varchar(100) primary key,
  value       text,
  is_secret   boolean not null default false,
  updated_at  timestamptz not null default now()
);

create table kfg_rt_trip_update (
  trip_update_id    bigserial primary key,
  raw_id            bigint not null references kfg_rt_raw (raw_id),
  entity_id         varchar(256),
  trip_id           varchar(256) not null,
  route_id          varchar(64),
  direction_id      int,
  trip_start_date   varchar(8),
  trip_start_time   varchar(8),
  trip_schedule_rel int,
  vehicle_id        varchar(256),
  vehicle_label     varchar(256),
  tu_timestamp      bigint,
  tu_delay          int,
  observed_at       timestamptz not null
);
create unique index kfg_rt_tu_uq on kfg_rt_trip_update (raw_id, entity_id);
create index kfg_rt_tu_ix1 on kfg_rt_trip_update (trip_id, observed_at);
create index kfg_rt_tu_ix2 on kfg_rt_trip_update (route_id, observed_at);
create index kfg_rt_tu_ix3 on kfg_rt_trip_update (observed_at);

create table kfg_rt_stop_time_update (
  stu_id                 bigserial primary key,
  raw_id                 bigint not null references kfg_rt_raw (raw_id),
  trip_id                varchar(256) not null,
  stop_sequence          int,
  stop_id                varchar(64),
  arrival_delay          int,
  arrival_time           bigint,
  arrival_uncertainty    int,
  departure_delay        int,
  departure_time         bigint,
  departure_uncertainty  int,
  schedule_relationship  int,
  sched_arrival_time     bigint,
  sched_departure_time   bigint,
  observed_at            timestamptz not null
);
create index kfg_rt_stu_ix1 on kfg_rt_stop_time_update (stop_id, observed_at);
create index kfg_rt_stu_ix2 on kfg_rt_stop_time_update (trip_id, stop_sequence, observed_at);
create index kfg_rt_stu_ix3 on kfg_rt_stop_time_update (observed_at);
create index kfg_rt_stu_ix4 on kfg_rt_stop_time_update (trip_id, stop_id, observed_at);
create unique index kfg_rt_stu_uq on kfg_rt_stop_time_update
  (raw_id, trip_id, coalesce(stop_sequence, -1), coalesce(stop_id, '~'));

create table kfg_rt_vehicle_position (
  vehicle_pos_id         bigserial primary key,
  raw_id                 bigint not null references kfg_rt_raw (raw_id),
  entity_id              varchar(256),
  trip_id                varchar(256),
  route_id               varchar(64),
  direction_id           int,
  trip_start_date        varchar(8),
  trip_schedule_rel      int,
  vehicle_id             varchar(64) not null,
  vehicle_label          varchar(256),
  latitude               numeric(12,6),
  longitude              numeric(12,6),
  bearing                numeric(12,6),
  speed                  numeric(12,6),
  current_stop_sequence  int,
  stop_id                varchar(64),
  current_status         int,
  vp_timestamp           bigint,
  congestion_level       int,
  occupancy_status       int,
  observed_at            timestamptz not null
);
create unique index kfg_rt_vp_uq on kfg_rt_vehicle_position (raw_id, vehicle_id);
create index kfg_rt_vp_ix1 on kfg_rt_vehicle_position (vehicle_id, observed_at);
create index kfg_rt_vp_ix2 on kfg_rt_vehicle_position (trip_id, observed_at);
create index kfg_rt_vp_ix3 on kfg_rt_vehicle_position (route_id, direction_id, observed_at);
create index kfg_rt_vp_ix4 on kfg_rt_vehicle_position (observed_at);

create table kfg_rt_alert (
  alert_row_id      bigserial primary key,
  raw_id            bigint not null references kfg_rt_raw (raw_id),
  alert_id          varchar(256),
  cause             int,
  effect            int,
  header_text       text,
  description_text  text,
  observed_at       timestamptz not null
);
create unique index kfg_rt_alert_uq on kfg_rt_alert (raw_id, alert_id);

create table kfg_rt_alert_entity (
  alert_entity_id  bigserial primary key,
  raw_id           bigint not null references kfg_rt_raw (raw_id),
  alert_row_id     bigint not null references kfg_rt_alert (alert_row_id),
  agency_id        varchar(64),
  route_id         varchar(64),
  route_type       int,
  trip_id          varchar(256),
  stop_id          varchar(64),
  affects_chosen   boolean not null default false
);
create index kfg_rt_alert_entity_ix1 on kfg_rt_alert_entity (route_id);
create index kfg_rt_alert_entity_ix2 on kfg_rt_alert_entity (alert_row_id);

-- Static GTFS
create table kfg_gtfs_load (
  load_id       bigserial primary key,
  raw_id        bigint not null references kfg_rt_raw (raw_id),
  loaded_at     timestamptz not null default now(),
  feed_version  varchar(64),
  gtfs_version  varchar(20)
);
create table kfg_st_route (
  route_id          varchar(64) primary key,
  agency_id         varchar(64),
  route_short_name  varchar(16),
  route_long_name   varchar(200),
  route_type        int
);
create table kfg_st_trip (
  trip_id        varchar(256) primary key,
  route_id       varchar(64) not null,
  service_id     varchar(64) not null,
  trip_headsign  varchar(200),
  direction_id   int,
  shape_id       varchar(64)
);
create index kfg_st_trip_ix1 on kfg_st_trip (route_id, service_id);
create table kfg_st_stop (
  stop_id    varchar(64) primary key,
  stop_name  varchar(200),
  stop_lat   numeric(12,6),
  stop_lon   numeric(12,6)
);
create table kfg_st_stop_time (
  trip_id         varchar(256) not null,
  stop_sequence   int not null,
  stop_id         varchar(64) not null,
  arrival_time    varchar(8),
  departure_time  varchar(8),
  arrival_secs    int,
  departure_secs  int,
  primary key (trip_id, stop_sequence)
);
create index kfg_st_stop_time_ix1 on kfg_st_stop_time (stop_id);
create table kfg_st_calendar (
  service_id  varchar(64) primary key,
  monday int, tuesday int, wednesday int, thursday int, friday int, saturday int, sunday int,
  start_date  varchar(8),
  end_date    varchar(8)
);
create table kfg_st_calendar_dates (
  service_id      varchar(64) not null,
  date_str        varchar(8) not null,
  exception_type  int,
  primary key (service_id, date_str)
);
create table kfg_chosen_route (
  route_short_name  varchar(16) primary key,
  route_id          varchar(64),
  note              varchar(200)
);

-- Aggregates
create table kfg_agg_route_hour (
  route_id varchar(64) not null, nap date not null, ora int not null,
  obs_count int not null default 0, tu_count int not null default 0,
  median_dep_delay numeric(12,6), p90_dep_delay numeric(12,6),
  avg_dep_delay numeric(12,6), pct_dep_gt5 numeric(12,6),
  primary key (route_id, nap, ora)
);
create table kfg_agg_headway (
  route_id varchar(64) not null, nap date not null, slot timestamptz not null, direction_id int not null,
  headway_avg_s numeric(12,6), headway_stddev_s numeric(12,6), cv numeric(12,6),
  extra_wait_s numeric(12,6), events_count int not null default 0,
  primary key (route_id, nap, slot, direction_id)
);
create table kfg_agg_missing (
  route_id varchar(64) not null, nap date not null, ora int not null,
  scheduled_trips int not null default 0, observed_trips int not null default 0,
  missing_trips int not null default 0, obs_count int not null default 0,
  primary key (route_id, nap, ora)
);
create table kfg_agg_stop_hour (
  route_id varchar(64) not null, nap date not null, ora int not null, stop_id varchar(64) not null,
  obs_count int not null default 0, avg_keses_s numeric(12,6), median_keses_s numeric(12,6),
  p90_keses_s numeric(12,6), pct_gt5 numeric(12,6),
  primary key (route_id, nap, ora, stop_id)
);
create table kfg_agg_stop_day (
  route_id varchar(64) not null, nap date not null, stop_id varchar(64) not null,
  obs_count int not null default 0, avg_keses_s numeric(12,6), median_keses_s numeric(12,6),
  p90_keses_s numeric(12,6), pct_gt5 numeric(12,6),
  primary key (route_id, nap, stop_id)
);
create table kfg_agg_route_day (
  route_id varchar(64) not null, nap date not null,
  obs_count int not null default 0, median_delay_s numeric(12,6), p90_delay_s numeric(12,6),
  pct_gt5 numeric(12,6), score numeric(12,6),
  primary key (route_id, nap)
);
create table kfg_agg_forecast (
  route_id varchar(64) not null, nap date not null, ora int not null,
  med_abs_err_s numeric(12,6), avg_abs_err_s numeric(12,6), within_1min_pct numeric(12,6),
  obs_count int not null default 0,
  primary key (route_id, nap, ora)
);
create table kfg_agg_scheduled (
  route_id varchar(64) not null, nap date not null, ora int not null,
  scheduled_trips int not null default 0,
  primary key (route_id, nap, ora)
);
create table kfg_alert_feed (
  alert_id bigserial primary key,
  route_id varchar(64) not null, nap date not null, ora int not null,
  hourly_pct_gt5 numeric(12,6), daily_pct_gt5 numeric(12,6),
  created_at timestamptz not null
);
create unique index kfg_alert_feed_uq on kfg_alert_feed (route_id, nap, ora);
create table kfg_trip_map (
  rt_trip_id varchar(256) primary key,
  route_id varchar(64) not null,
  static_trip_id varchar(256),
  mapped_at timestamptz not null
);
create table kfg_weather_hour (
  nap date not null, ora int not null,
  precip_mm numeric(12,6), temp_c numeric(12,6),
  primary key (nap, ora)
);
create table kfg_pred_next (
  route_id varchar(64) not null, pred_nap date not null, pred_ora int not null,
  pred_score numeric(12,6), days_used int not null default 0, computed_at timestamptz,
  primary key (route_id, pred_nap, pred_ora)
);
create table kfg_pred_headway (
  route_id varchar(64) not null, nap date not null, pred_slot timestamptz not null, direction_id int not null,
  vart_cv numeric(12,6), vart_extra_wait_s numeric(12,6), slots_used int not null default 0,
  computed_at timestamptz,
  primary key (route_id, nap, pred_slot, direction_id)
);
create table kfg_pred_stop (
  route_id varchar(64) not null, stop_id varchar(64) not null, nap date not null, pred_ora int not null,
  vart_keses_s numeric(12,6), also_s numeric(12,6), felso_s numeric(12,6),
  obs_count int not null default 0, computed_at timestamptz,
  primary key (route_id, stop_id, nap, pred_ora)
);
create table kfg_alert_impact (
  impact_id bigserial primary key,
  alert_row_id bigint not null,
  route_id varchar(64) not null, nap date not null, ora int not null,
  pct_gt5_zavaros_ora numeric(12,6), pct_gt5_atlag numeric(12,6), kulonbseg_pct numeric(12,6),
  computed_at timestamptz
);
create unique index kfg_alert_impact_uq on kfg_alert_impact (alert_row_id, route_id);
create index kfg_alert_impact_ix1 on kfg_alert_impact (nap);

-- Status, digest, push
create table kfg_api_status (
  status_id bigserial primary key,
  service varchar(32) not null,
  checked_at timestamptz not null default now(),
  http_status int, latency_ms int,
  ok_flag boolean not null default false,
  note varchar(400)
);
create index kfg_api_status_ix1 on kfg_api_status (service, checked_at);
create table kfg_daily_digest (
  digest_id bigserial primary key,
  nap date not null,
  created_at timestamptz not null default now(),
  atlag_median_perc numeric(12,6),
  legjobb_vonal varchar(64), legjobb_perc numeric(12,6),
  legrosszabb_vonal varchar(64), legrosszabb_perc numeric(12,6),
  hianyzo_jaratok int, riasztasok int,
  szoveg text not null
);
create index kfg_daily_digest_ix1 on kfg_daily_digest (nap);
create table kfg_push_subscription (
  subscription_id bigserial primary key,
  endpoint text not null,
  p256dh varchar(512),
  auth varchar(128),
  user_agent varchar(512),
  created_at timestamptz
);
create unique index kfg_push_sub_uq on kfg_push_subscription (endpoint);
