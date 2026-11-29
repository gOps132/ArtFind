-- On-demand search query cache for Cloudflare Worker search-and-grow API.
-- Prevents redundant upstream Bluesky/Mastodon calls for repeated niche queries.

create table if not exists public.search_cache (
  query_key text primary key,
  platform text not null default 'bluesky',
  result_count integer not null default 0,
  searched_at timestamptz not null default now(),
  expires_at timestamptz not null
);

create index if not exists idx_search_cache_expires_at
  on public.search_cache (expires_at);

alter table public.search_cache enable row level security;
