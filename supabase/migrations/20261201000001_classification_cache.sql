-- Content-hash cache for text + cover-thumbnail classification (Cloudflare Workers AI).
-- Ensures unchanged thumbnails and bios are never classified twice.

create table if not exists public.classification_cache (
  content_hash text primary key,
  target_type text not null check (target_type in ('thumbnail', 'text', 'combined')),
  model_version text not null,
  rating text not null check (rating in ('sfw', 'nsfw', 'uncertain')),
  confidence real not null default 0,
  suggested_style_tags text[] not null default '{}',
  suggested_category_tags text[] not null default '{}',
  raw_response jsonb not null default '{}'::jsonb,
  classified_at timestamptz not null default now()
);

create index if not exists idx_classification_cache_classified_at
  on public.classification_cache (classified_at desc);

alter table public.classification_cache enable row level security;
