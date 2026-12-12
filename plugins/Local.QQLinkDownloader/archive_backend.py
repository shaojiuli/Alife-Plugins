"""Local-only JSON protocol. Cookies/passwords are never emitted or logged."""
import sys, os, json, sqlite3, re, time, datetime, logging, zipfile, hashlib, contextlib, http.cookiejar, shutil, secrets
from pathlib import Path
BASE = Path(__file__).resolve().parent
sys.path[:0] = [str(BASE), str(BASE / 'packages'), str(BASE / 'archive-packages')]
from gallery_dl import config, extractor, job
from gallery_dl.extractor.message import Message

logging.disable(logging.CRITICAL)
UTC8 = datetime.timezone(datetime.timedelta(hours=8))
MEDIA = {'.jpg', '.jpeg', '.png', '.webp', '.gif', '.mp4', '.webm', '.mov'}
IMAGES = {'.jpg', '.jpeg', '.png', '.webp', '.gif'}

class PublicError(Exception):
    def __init__(self,message,code=''):
        super().__init__(message);self.code=code

def configure(req):
    config.clear()
    opts = {'cookies': req.get('cookies') or None, 'retweets': False,
            'quoted': False, 'replies': True, 'conversations': False,
            'pinned': False, 'cards': False, 'articles': False,
            'videos': True, 'previews': False, 'text-tweets': False,
            'retries': 1, 'timeout': 20, 'sleep-request': 0.3}
    for key, value in opts.items(): config.set(('extractor','twitter'),key,value)
    config.set(('extractor',), 'retries', 1)
    config.set(('extractor',), 'timeout', 20)
    if req.get('proxy'): config.set(('extractor',), 'proxy', req['proxy'])
    config.set(('downloader','http'), 'filesize-max', int(req['max_file_mb'])*1024**2)
    config.set(('output',), 'mode', 'null')
    config.set(('output',), 'progress', False)
    config.set(('output',), 'log', False)

def connect(root):
    root.mkdir(parents=True, exist_ok=True)
    db=sqlite3.connect(root / 'updates.sqlite3',timeout=20)
    db.row_factory=sqlite3.Row
    db.executescript('''
    PRAGMA journal_mode=WAL;
    CREATE TABLE IF NOT EXISTS authors(handle TEXT PRIMARY KEY, nickname TEXT,
      total_tweets INTEGER, synced REAL DEFAULT 0, complete INTEGER DEFAULT 0);
    CREATE TABLE IF NOT EXISTS posts(id TEXT PRIMARY KEY, author TEXT NOT NULL,
      published TEXT, content TEXT, media_count INTEGER, image_count INTEGER,
      metadata TEXT, folder TEXT, downloaded INTEGER DEFAULT 0, seen REAL);
    CREATE INDEX IF NOT EXISTS post_order ON posts(author,published DESC,id DESC);
    CREATE TABLE IF NOT EXISTS assets(post_id TEXT,filename TEXT,kind TEXT,bytes INTEGER,
      relative_path TEXT,PRIMARY KEY(post_id,filename));
    CREATE TABLE IF NOT EXISTS random_history(scope TEXT,author TEXT,last_post_id TEXT,
      selected_at REAL,PRIMARY KEY(scope,author));
    ''')
    if 'listed' not in {r[1] for r in db.execute('PRAGMA table_info(posts)')}:
        db.execute('ALTER TABLE posts ADD COLUMN listed INTEGER DEFAULT 1')
        db.commit()
    if 'media_types' not in {r[1] for r in db.execute('PRAGMA table_info(posts)')}:
        db.execute("ALTER TABLE posts ADD COLUMN media_types TEXT DEFAULT '{}'")
        db.commit()
    columns={r[1] for r in db.execute('PRAGMA table_info(posts)')}
    migrate='sensitive' not in columns
    for name,definition in [('sensitive','INTEGER'),('sensitive_flags',"TEXT DEFAULT '[]'"),('media_number','INTEGER')]:
        if name not in columns:db.execute(f'ALTER TABLE posts ADD COLUMN {name} {definition}')
    if migrate:
        for row in db.execute('SELECT id,metadata FROM posts').fetchall():
            try:flag,flags=sensitivity(json.loads(row['metadata']))
            except (ValueError,TypeError):flag,flags=None,[]
            db.execute('UPDATE posts SET sensitive=?,sensitive_flags=? WHERE id=?',(flag,json.dumps(flags),row['id']))
        for row in db.execute('SELECT DISTINCT author FROM posts').fetchall():rebuild_numbers(db,row['author'])
    metric_columns=['reply_count','favorite_count','retweet_count','quote_count','bookmark_count','view_count']
    migrate_metrics='reply_count' not in columns
    for name in metric_columns:
        if name not in columns:db.execute(f'ALTER TABLE posts ADD COLUMN {name} INTEGER')
    if migrate_metrics:
        for row in db.execute('SELECT id,metadata FROM posts').fetchall():
            try:meta=json.loads(row['metadata'])
            except (ValueError,TypeError):meta={}
            values=[metric_int(meta,name) for name in metric_columns]
            db.execute('UPDATE posts SET reply_count=?,favorite_count=?,retweet_count=?,quote_count=?,bookmark_count=?,view_count=? WHERE id=?',(*values,row['id']))
    author_columns={r[1] for r in db.execute('PRAGMA table_info(authors)')}
    if 'full_synced' not in author_columns:
        db.execute('ALTER TABLE authors ADD COLUMN full_synced INTEGER DEFAULT 0')
    db.commit()
    return db

def normal_date(value):
    if isinstance(value,datetime.datetime): d=value
    else:
        try: d=datetime.datetime.fromisoformat(str(value))
        except (ValueError,TypeError): return ''
    if d.tzinfo is None: d=d.replace(tzinfo=datetime.timezone.utc)
    return d.astimezone(UTC8).isoformat()

def safe_name(s,limit=90):
    s=re.sub(r'[<>:"/\\|?*\x00-\x1f]', '_',s)
    return s[:limit].rstrip(' .') or '无文案'

def preview(s,limit):
    s=' '.join((s or '').split())
    return s[:limit]+('…' if len(s)>limit else '') if s else '无文案'

def media_kind(meta):
    kind=str(meta.get('type') or '').lower()
    if kind=='animated_gif' or str(meta.get('extension','')).lower()=='gif':return 'gif'
    if kind=='photo' or '.'+str(meta.get('extension','')).lower() in IMAGES:return 'image'
    if kind=='video' or '.'+str(meta.get('extension','')).lower() in {'.mp4','.webm','.mov'}:return 'video'
    return 'unknown'

def type_counts(meta,fallback_images=0):
    counts={'image':0,'gif':0,'video':0,'unknown':0}
    for asset in meta.get('_media_assets',[]):counts[asset.get('kind','unknown')]+=1
    if not sum(counts.values()):
        counts['image']=int(fallback_images or 0)
        counts['unknown']=max(0,int(meta.get('count') or 0)-counts['image'])
    return counts

def type_summary(counts):
    return '_'.join(f'{label}{counts.get(kind,0)}' for kind,label in [('image','图'),('gif','动图'),('video','视频'),('unknown','待分类')] if counts.get(kind,0)) or '媒体0'

def sensitivity(meta):
    flags=set()
    for item in [meta]+list(meta.get('_media_assets') or []):
        value=item.get('sensitive_flags') or []
        if isinstance(value,str):value=[value]
        if isinstance(value,(list,tuple,set)):flags.update(str(v) for v in value if v)
        warning=item.get('sensitive_media_warning')
        if isinstance(warning,dict):flags.update(str(k) for k,v in warning.items() if v)
    value=meta.get('sensitive')
    if value is None:value=meta.get('possibly_sensitive')
    flag=1 if value is True or value==1 or flags else (0 if value is False or value==0 else None)
    return flag,sorted(flags)

def rebuild_numbers(db,author):
    db.execute('UPDATE posts SET media_number=NULL WHERE author=? AND listed=0',(author,))
    db.execute('''WITH ranked AS (
      SELECT id,ROW_NUMBER() OVER(ORDER BY published ASC,CAST(id AS INTEGER) ASC) AS n
      FROM posts WHERE author=? AND listed=1)
      UPDATE posts SET media_number=(SELECT n FROM ranked WHERE ranked.id=posts.id)
      WHERE author=? AND listed=1''',(author,author))

def metric_int(meta,key):
    value=meta.get(key)
    if value is None or isinstance(value,bool):return None
    try:return int(value)
    except (ValueError,TypeError):return None

def post_info(meta):
    author=meta.get('author') or meta.get('user') or {}
    name=author.get('name') or ''
    if not re.fullmatch(r'[A-Za-z0-9_]{1,15}',name):
        raise PublicError('未能取得有效的作者账号，未创建归档目录。')
    return str(meta['tweet_id']),name.lower(),normal_date(meta.get('date')),str(meta.get('content') or '')

def upsert(db, meta, image_count=None):
    pid,author,date,content=post_info(meta)
    count=int(meta.get('count') or 0)
    listed=1 if count>0 else 0
    packed=json.dumps(meta,ensure_ascii=False,default=str)
    existing=db.execute('SELECT image_count FROM posts WHERE id=?',(pid,)).fetchone()
    images=image_count if image_count is not None else (existing[0] if existing else 0)
    metrics=[metric_int(meta,name) for name in ('reply_count','favorite_count','retweet_count','quote_count','bookmark_count','view_count')]
    db.execute('''INSERT INTO posts(id,author,published,content,media_count,image_count,metadata,seen,listed,
      reply_count,favorite_count,retweet_count,quote_count,bookmark_count,view_count)
      VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?) ON CONFLICT(id) DO UPDATE SET
      author=excluded.author,published=excluded.published,content=excluded.content,
      media_count=excluded.media_count,image_count=excluded.image_count,
      metadata=excluded.metadata,seen=excluded.seen,listed=excluded.listed,
      reply_count=COALESCE(posts.reply_count,excluded.reply_count),
      favorite_count=COALESCE(posts.favorite_count,excluded.favorite_count),
      retweet_count=COALESCE(posts.retweet_count,excluded.retweet_count),
      quote_count=COALESCE(posts.quote_count,excluded.quote_count),
      bookmark_count=COALESCE(posts.bookmark_count,excluded.bookmark_count),
      view_count=COALESCE(posts.view_count,excluded.view_count)''',
      (pid,author,date,content,count,images,packed,time.time(),listed,*metrics))
    db.execute('UPDATE posts SET media_types=? WHERE id=?',(json.dumps(type_counts(meta,images)),pid))
    flag,flags=sensitivity(meta)
    db.execute('UPDATE posts SET sensitive=COALESCE(?,sensitive),sensitive_flags=CASE WHEN ? IS NULL THEN sensitive_flags ELSE ? END WHERE id=?',
               (flag,flag,json.dumps(flags),pid))
    profile=meta.get('author') or meta.get('user') or {}
    db.execute('''INSERT INTO authors(handle,nickname,total_tweets) VALUES(?,?,?)
      ON CONFLICT(handle) DO UPDATE SET nickname=excluded.nickname,
      total_tweets=COALESCE(excluded.total_tweets,authors.total_tweets)''',
      (author,profile.get('nick') or author,profile.get('statuses_count')))
    return pid

def natural_key(path):
    return [int(part) if part.isdigit() else part.lower() for part in re.split(r'(\d+)',Path(path).name)]

def has_media_file(folder,name):
    if Path(name).name!=name:return False
    candidates=[name]
    m=re.fullmatch(r'(\d+)_(\d+)(\.[^.]+)',name)
    if m:
        candidates.append(f'{m[1]}_{int(m[2]):02d}{m[3]}')
        candidates.append(f'{m[1]}_{int(m[2])}{m[3]}')
    return any((folder/c).is_file() and (folder/c).stat().st_size>0 for c in candidates)

def format_size(num_bytes):
    size=float(max(0,num_bytes))
    for unit in ('B','KB','MB','GB'):
        if size<1024 or unit=='GB':
            return f'{int(size)} B' if unit=='B' else f'{size:.2f} {unit}'
        size/=1024

def post_folder_bytes(folder):
    total=0
    for file in folder.iterdir():
        if file.is_file() and (file.suffix.lower() in MEDIA or file.name in ('链接.txt','文案.txt','帖子信息.json')):
            total+=file.stat().st_size
    return total

def collect(url, limit, wanted_author=None, include_text=False, stop_ids=None, overlap_hit=None):
    ext=extractor.find(url)
    if ext is None: raise PublicError('下载器不支持这个链接。')
    posts={}; images={}; complete=True;current=''
    try:
        for message in ext:
            if message[0] == Message.Directory:
                meta=message[2]
                if not meta.get('tweet_id') or (not include_text and not meta.get('count')): continue
                pid,author,_,_=post_info(meta)
                if wanted_author and author != wanted_author:current='';continue
                if stop_ids and pid in stop_ids:
                    if overlap_hit is not None: overlap_hit[0]=True
                    break
                if limit and limit>0 and pid not in posts and len(posts)>=limit:
                    complete=False;break
                posts[pid]=dict(meta);posts[pid]['_media_assets']=[];images.setdefault(pid,0);current=pid
            elif message[0] == Message.Url:
                meta=message[2];pid=str(meta.get('tweet_id') or current)
                if pid in posts and ('.'+str(meta.get('extension','')).lower()) in IMAGES:
                    images[pid]+=1
                if pid in posts:
                    num=meta.get('num',len(posts[pid]['_media_assets'])+1)
                    num_str=f'{int(num):02d}' if str(num).isdigit() else str(num)
                    posts[pid]['_media_assets'].append({'filename':f"{pid}_{num_str}.{meta.get('extension','')}",'kind':media_kind(meta),'sensitive_flags':list(meta.get('sensitive_flags') or [])})
    except Exception as exc:
        # Raw network errors can contain cookie/proxy info. Return fixed text only.
        name=type(exc).__name__
        detail=str(exc).lower()
        if any(s in detail for s in ('could not authenticate','invalid or expired token','session has expired','401 unauthorized')):
            raise PublicError('Cookie 已过期或失效，请重新登录 X 并更新 Cookie 文件。','cookie_invalid') from None
        if 'Auth' in name: raise PublicError('X 登录状态无效或无访问权限，请更新本地 Cookie 文件。') from None
        if 'NotFound' in name: raise PublicError('未找到该作者或推文，可能已删除或账号名有误。') from None
        raise PublicError('获取 X 内容失败，可能是访问限制、频率限制或网络问题；本次未更新完整索引。') from None
    return posts,images,complete

def valid_auth(path):
    try:
        jar=http.cookiejar.MozillaCookieJar(path or '')
        jar.load(ignore_discard=True,ignore_expires=False)
        return any(c.name=='auth_token' and c.value and (c.domain.lstrip('.') in ('x.com','twitter.com')) for c in jar)
    except Exception:return False

def refresh(db,author,req,required=1):
    old=db.execute('SELECT * FROM authors WHERE handle=?',(author,)).fetchone()
    cached=db.execute('SELECT COUNT(*) FROM posts WHERE author=? AND listed=1',(author,)).fetchone()[0]
    if old and time.time()-old['synced']<int(req['index_ttl']) and (cached>=required or old['complete']):
        return old
    if not valid_auth(req.get('cookies')):
        from cookie_health import inspect_local
        state=inspect_local(req.get('cookies'))
        raise PublicError(state['message'],'cookie_local')
    limit=max(required+5,int(req['index_limit']))
    limit=min(limit,10000)
    posts,images,complete=collect(f'https://x.com/{author}/media',limit,author)
    if not posts:
        raise PublicError('当前未读到该作者的媒体作品；可能没有媒体、账号受限或 Cookie 已失效。')
    with db:
        if complete:db.execute('UPDATE posts SET listed=0 WHERE author=?',(author,))
        for pid,meta in posts.items(): upsert(db,meta,images.get(pid,0))
        db.execute('UPDATE authors SET synced=?,complete=? WHERE handle=?',(time.time(),int(complete),author))
    return db.execute('SELECT * FROM authors WHERE handle=?',(author,)).fetchone()

def ordered(db,author):
    with db:rebuild_numbers(db,author)
    return db.execute('SELECT * FROM posts WHERE author=? AND listed=1 AND media_count>0 ORDER BY published DESC,CAST(id AS INTEGER) DESC',(author,)).fetchall()

def locate_post(db,root,pid):
    row=db.execute('SELECT * FROM posts WHERE id=?',(pid,)).fetchone()
    if row:return json.loads(row['metadata'])
    candidates=list(root.glob(f'*/{pid}'))+list(root.glob(f'*-{pid}'))
    for folder in candidates:
        if not folder.resolve().is_relative_to(root):continue
        p=folder/'帖子信息.json'
        if not p.is_file():continue
        try:
            meta=json.loads(p.read_text(encoding='utf-8'))
            if str(meta.get('tweet_id'))!=pid or not meta.get('count'):continue
            with db:upsert(db,meta)
            return meta
        except (ValueError,KeyError,PublicError):continue
    return None

def migrate_layout(db,root):
    # Only move verified direct children of the explicitly configured archive root.
    moved=0
    for old in list(root.iterdir()):
        if not old.is_dir() or old.is_symlink():continue
        match=re.fullmatch(r'([A-Za-z0-9_]{1,15})-(\d+)',old.name)
        if not match:continue
        target=(root/match[1].lower()/match[2]).resolve()
        if old.resolve().parent!=root or target.parent.parent!=root:raise PublicError('目录迁移路径校验失败。')
        target.parent.mkdir(exist_ok=True)
        if target.exists():
            # Never overwrite a second existing archive during migration.
            raise PublicError('新旧目录同时存在，已停止迁移以避免覆盖文件。')
        old.rename(target);moved+=1
    with db:
        for folder in root.glob('*/*'):
            if not folder.is_dir() or not folder.name.isdigit() or not re.fullmatch(r'[A-Za-z0-9_]{1,15}',folder.parent.name):continue
            p=folder/'帖子信息.json'
            if not p.is_file():continue
            try:meta=json.loads(p.read_text(encoding='utf-8'));pid,author,date,content=post_info(meta)
            except (ValueError,KeyError,PublicError):continue
            if pid!=folder.name or author!=folder.parent.name:continue
            upsert(db,meta)
            db.execute('UPDATE posts SET folder=? WHERE id=?',(str(folder),pid))
            kinds={a['filename']:a['kind'] for a in meta.get('_media_assets',[])}
            db.execute('DELETE FROM assets WHERE post_id=?',(pid,))
            for file in folder.iterdir():
                if file.is_file() and file.suffix.lower() in MEDIA:
                    db.execute('INSERT INTO assets VALUES(?,?,?,?,?)',(pid,file.name,kinds.get(file.name) or media_kind({'extension':file.suffix[1:]}),file.stat().st_size,str(file.relative_to(root))))
            # Rename old date-only ZIPs to include the two-digit year without rebuilding them.
            if date:
                old_stamp=datetime.datetime.fromisoformat(date).strftime('%m%d%H')
                new_stamp=datetime.datetime.fromisoformat(date).strftime('%y%m%d%H')
                for archive in folder.glob(f'{author}@_{old_stamp}__*.zip'):
                    target=archive.with_name(archive.name.replace(f'@_{old_stamp}__',f'@_{new_stamp}__',1))
                    if target.exists():continue
                    if archive.resolve().parent!=folder.resolve() or target.resolve().parent!=folder.resolve():raise PublicError('ZIP迁移路径无效。')
                    archive.rename(target)
    return moved

def list_posts(db,author,page,req):
    size=max(1,min(20,int(req['page_size'])))
    info=refresh(db,author,req,page*size)
    rows=ordered(db,author)
    suffix='' if info['complete'] else '（尚未全量，数量为已索引范围）'
    total=str(info['total_tweets']) if info['total_tweets'] is not None else '暂不可得'
    nickname=' '.join((info['nickname'] or '').split())
    display=f'@{author}'+(f' {nickname}' if nickname and nickname.casefold()!=author.casefold() else '')
    title=f'{display} 平台总推文数：{total}；本地索引 {len(rows)} 个媒体作品{suffix}。'
    selected=rows[(page-1)*size:page*size]
    if not selected:
        return {'ok':True,'text':title+f'\n没有第 {page} 页。','posts':[]}
    lines=[title,f'第 {page} 页：']
    for position,row in enumerate(selected,(page-1)*size+1):
        date=datetime.datetime.fromisoformat(row['published']).strftime('%y年%m月%d日%H时') if row['published'] else '时间未知'
        counts=json.loads(row['media_types'] or '{}') or type_counts(json.loads(row['metadata']),row['image_count'])
        marker='🔞' if row['sensitive']==1 else ''
        lines.append(f"{position}. {marker}{type_summary(counts)}_{date}_{preview(row['content'],max(1,min(200,int(req['preview_length']))))}")
    return {'ok':True,'text':'\n'.join(lines),'posts':[]}

def save_post(db,meta,root,req,build_zip=True):
    pid,author,date,content=post_info(meta)
    folder=root/author/pid
    folder.mkdir(parents=True,exist_ok=True)
    link=f'https://x.com/{author}/status/{pid}'
    (folder/'链接.txt').write_text(link+'\n',encoding='utf-8')
    if content: (folder/'文案.txt').write_text(content,encoding='utf-8')
    (folder/'帖子信息.json').write_text(json.dumps(meta,ensure_ascii=False,default=str,indent=2),encoding='utf-8')
    expected=int(meta.get('count') or 0)
    if expected<=0:
        with db:
            upsert(db,meta,0)
            db.execute('UPDATE posts SET folder=?,downloaded=1 WHERE id=?',(str(folder),pid))
            db.execute('DELETE FROM assets WHERE post_id=?',(pid,))
            rebuild_numbers(db,author)
        return {'id':pid,'author':author,'date':date,'text':content,'url':link,'files':[],'folder':str(folder),'archive':'','media_types':type_counts(meta,0)}
    config.set(('extractor',),'base-directory',str(folder))
    config.set(('extractor',),'directory',[])
    config.set(('extractor',),'filename','{tweet_id}_{num:>02}.{extension}')
    config.set(('extractor',),'image-range','1-30')
    files=sorted((p for p in folder.iterdir() if p.suffix.lower() in MEDIA and p.stat().st_size>0),key=natural_key)
    expected=int(meta.get('count') or 0)
    # Discover complete local archives even if the old database missed their state.
    known=db.execute('SELECT filename,bytes FROM assets WHERE post_id=?',(pid,)).fetchall()
    required=[a['filename'] for a in known] if known else [a.get('filename','') for a in meta.get('_media_assets',[])]
    complete=False
    if known:
        verified=[folder/a['filename'] for a in known if Path(a['filename']).name==a['filename'] and (folder/a['filename']).is_file() and (folder/a['filename']).stat().st_size==a['bytes']]
        complete=len(verified)>=expected and len(verified)==len(known) and expected>0
        if complete:files=sorted(verified,key=natural_key)
        else:
            for a in known:
                file=folder/a['filename']
                if Path(a['filename']).name!=a['filename'] or not file.is_file() or file.stat().st_size==a['bytes']:continue
                target=file.with_name(file.name+f'.damaged-{time.time_ns()}')
                if file.resolve().parent!=folder.resolve() or target.resolve().parent!=folder.resolve():raise PublicError('本地媒体路径校验失败。')
                file.rename(target)
    else:
        names=[a.get('filename','') for a in meta.get('_media_assets',[])]
        if len(names)>=expected and expected>0:
            complete=all(has_media_file(folder,n) for n in names)
        else:complete=len(files)>=expected and expected>0
    if not files and req.get('legacy_root'):
        legacy=(Path(req['legacy_root'])/'Media'/pid).resolve()
        if legacy.parent.name=='Media' and legacy.exists():
            for old in legacy.iterdir():
                if old.is_file() and old.suffix.lower() in MEDIA:shutil.copy2(old,folder/old.name)
            files=sorted((p for p in folder.iterdir() if p.suffix.lower() in MEDIA and p.stat().st_size>0),key=natural_key)
            if len(files)>=expected:complete=True
    if not complete:
        result=job.DownloadJob(link).run()
        files=sorted((p for p in folder.iterdir() if p.suffix.lower() in MEDIA and p.stat().st_size>0),key=natural_key)
        all_present=all(has_media_file(folder,n) for n in required)
        if result or len(files)<expected or not all_present:
            raise PublicError('媒体未完整下载，已保留链接和文案；可能有媒体超过大小上限或无法访问。')
    if sum(p.stat().st_size for p in files)>int(req['max_total_mb'])*1024**2:
        raise PublicError('帖子媒体总大小超过插件限制，已保留本地文件，未发送。')
    images=sum(p.suffix.lower() in IMAGES for p in files)
    with db:
        upsert(db,meta,images)
        db.execute('UPDATE posts SET folder=?,downloaded=1 WHERE id=?',(str(folder),pid))
        kinds={a['filename']:a['kind'] for a in meta.get('_media_assets',[])}
        db.execute('DELETE FROM assets WHERE post_id=?',(pid,))
        for p in files:
            kind=kinds.get(p.name) or media_kind({'extension':p.suffix[1:]})
            db.execute('INSERT INTO assets VALUES(?,?,?,?,?)',(pid,p.name,kind,p.stat().st_size,str(p.relative_to(root))))
        rebuild_numbers(db,author)
    result={'id':pid,'author':author,'date':date,'text':content,'url':link,'files':[str(p) for p in files],'folder':str(folder),'archive':'','media_types':type_counts(meta,images)}
    counts=type_counts(meta,images)
    if build_zip and req.get('zip_enabled',False) and len(files)>=max(2,min(30,int(req['zip_threshold']))):
        import pyzipper
        stamp=datetime.datetime.fromisoformat(date).strftime('%y%m%d%H') if date else '时间未知'
        name=safe_name(f'{author}@_{stamp}__{preview(content,10)}',140)+'.zip'
        password=str(req.get('password','')) if req.get('encrypt',False) else ''
        if req.get('encrypt',False) and not password:raise PublicError('已启用压缩包密码，但密码为空；请在模块设置填写密码。')
        # Hash is private local cache key, not an archive filename or public output.
        key=hashlib.sha256(json.dumps([password,[(p.name,p.stat().st_size,p.stat().st_mtime_ns) for p in files],content],ensure_ascii=False).encode()).hexdigest()
        archive=folder/name;marker=folder/'.zip-cache'
        if not (archive.exists() and marker.exists() and marker.read_text(encoding='ascii')==key):
            temp=folder/(name+'.tmp')
            try:
                cls=pyzipper.AESZipFile if password else zipfile.ZipFile
                with cls(temp,'w',compression=zipfile.ZIP_DEFLATED,compresslevel=1) as z:
                    if password: z.setpassword(password.encode('utf-8'));z.setencryption(pyzipper.WZ_AES,nbits=256)
                    for p in files+[folder/'链接.txt',folder/'帖子信息.json']+([folder/'文案.txt'] if content else []): z.write(p,p.name)
                os.replace(temp,archive);marker.write_text(key,encoding='ascii')
            finally:
                if temp.exists():temp.unlink()
        result['archive']=str(archive)
    return result

def execute(req):
    if not req.get('archive_root'):raise PublicError('请先设置媒体归档目录。')
    root=Path(req['archive_root']).resolve()
    if req.get('action')=='bundle':return bundle(req,root)
    configure(req)
    if req.get('action')=='check_cookie':
        from cookie_health import check
        state=check(req,root,extractor)
        return {'ok':True,'text':state['message'],'posts':[],'cookie':state}
    with contextlib.closing(connect(root)) as db:
        action=req.get('action','post')
        if action.startswith('notification_'):
            import subscription_backend
            return subscription_backend.execute(db,req,sys.modules[__name__])
        if action=='stats':
            authors=db.execute('SELECT COUNT(DISTINCT author) FROM posts WHERE listed=1').fetchone()[0]
            posts=db.execute('SELECT COUNT(*) FROM posts WHERE listed=1').fetchone()[0]
            downloaded=db.execute('SELECT COUNT(*) FROM posts WHERE downloaded=1').fetchone()[0]
            return {'ok':True,'text':f'{authors} 位作者 · {posts} 个媒体作品 · {downloaded} 个已下载归档','posts':[]}
        if action=='migrate':
            moved=migrate_layout(db,root)
            return {'ok':True,'text':f'目录迁移完成：{moved} 个旧目录；数据库路径已更新。','posts':[]}
        if action=='download_all':
            author=str(req.get('author','')).lower().lstrip('@')
            if not re.fullmatch(r'[A-Za-z0-9_]{1,15}',author): raise PublicError('作者账号格式不正确。')
            if not valid_auth(req.get('cookies')):
                from cookie_health import inspect_local
                state=inspect_local(req.get('cookies'))
                raise PublicError(state['message'],'cookie_local')
            author_row=db.execute('SELECT full_synced FROM authors WHERE handle=?',(author,)).fetchone()
            incremental=bool(author_row and author_row['full_synced'])
            stop_ids={r[0] for r in db.execute('SELECT id FROM posts WHERE author=? AND downloaded=1',(author,)).fetchall()} if incremental else set()
            overlap_hit=[False]
            config.set(('extractor','twitter'),'text-tweets',True)
            posts,images,complete=collect(f'https://x.com/{author}/tweets',None,author,include_text=True,stop_ids=stop_ids,overlap_hit=overlap_hit)
            if not posts:
                if incremental and overlap_hit[0]:
                    return {'ok':True,'text':f'已完成 @{author} 增量下载：新增 0 个帖子（检查到本地重叠记录已停止），无需更新。','posts':[]}
                raise PublicError('当前未读到该作者的帖子；可能没有内容、账号受限或 Cookie 已失效。')
            media_posts=0;text_posts=0;failed=0;total_bytes=0
            for pid,meta in sorted(posts.items(),key=lambda kv:int(kv[0])):
                if int(meta.get('count') or 0)>0:media_posts+=1
                else:text_posts+=1
                try:
                    saved=save_post(db,meta,root,req,build_zip=False)
                    total_bytes+=post_folder_bytes(Path(saved['folder']))
                except PublicError:
                    failed+=1
                    with db:upsert(db,meta,images.get(pid,0))
            with db:db.execute('UPDATE authors SET synced=?,full_synced=1 WHERE handle=?',(time.time(),author))
            size_text=format_size(total_bytes)
            if incremental:
                overlap_note='（检查到本地重叠记录已停止）' if overlap_hit[0] else ''
                summary=f'已完成 @{author} 增量下载：更新 {len(posts)} 个帖子（含媒体 {media_posts} 个、纯文字 {text_posts} 个），新增大小 {size_text}{overlap_note}'+(f'，另有 {failed} 个媒体下载失败（已写入数据库）' if failed else '')+'。'
            else:
                summary=f'已完成 @{author} 全量下载：共下载 {len(posts)} 个帖子（含媒体 {media_posts} 个、纯文字 {text_posts} 个），总大小 {size_text}'+(f'，另有 {failed} 个媒体下载失败（已写入数据库）' if failed else '')+'。'
            return {'ok':True,'text':summary,'posts':[]}
        if action in ('list','author','random'):
            author=str(req.get('author','')).lower().lstrip('@')
            if not re.fullmatch(r'[A-Za-z0-9_]{1,15}',author): raise PublicError('作者账号格式不正确。')
            index=max(0,int(req.get('index',0)))
            if action=='list':return list_posts(db,author,index,req)
            info=refresh(db,author,req,1 if action=='random' else max(1,index))
            rows=ordered(db,author)
            if not rows:raise PublicError('该作者当前没有可读取的媒体作品。')
            if index>len(rows):
                text=f'@{author} 一共就只有 {len(rows)} 个可下载作品。' if info['complete'] else f'@{author} 目前索引到 {len(rows)} 个作品，尚未完成全量索引，无法确认第 {index} 条。'
                return {'ok':True,'text':text,'posts':[]}
            if action=='random':
                scope=str(req.get('scope') or 'local')
                last=db.execute('SELECT last_post_id FROM random_history WHERE scope=? AND author=?',(scope,author)).fetchone()
                candidates=[row for row in rows if not last or row['id']!=last[0]] if len(rows)>1 else rows
                selected=secrets.choice(candidates)
                with db:db.execute('INSERT INTO random_history VALUES(?,?,?,?) ON CONFLICT(scope,author) DO UPDATE SET last_post_id=excluded.last_post_id,selected_at=excluded.selected_at',(scope,author,selected['id'],time.time()))
            else:selected=rows[max(1,index)-1]
            meta=json.loads(selected['metadata'])
        else:
            url=str(req.get('url',''))
            match=re.fullmatch(r'https://x\.com/i/status/(\d+)',url)
            if not match:raise PublicError('不支持的推文链接。')
            pid=match[1]
            meta=locate_post(db,root,pid)
            if meta is None:
                posts,_,_=collect(url,1)
                if pid not in posts: raise PublicError('没有读到这条推文的媒体。')
                meta=posts[pid]
        post=save_post(db,meta,root,req)
        return {'ok':True,'text':'','posts':[post]}

def bundle(req,root):
    import pyzipper
    entries=[];posts=req.get('posts') or [];seen=set()
    media_only=bool(req.get('media_only',False))
    allowed_meta=() if media_only else ('链接.txt','文案.txt','帖子信息.json')
    for raw in posts:
        p={k.lower():v for k,v in raw.items()}
        author=str(p.get('author',''));pid=str(p.get('id',''))
        if not re.fullmatch(r'[A-Za-z0-9_]{1,15}',author) or not pid.isdigit():raise PublicError('合并归档参数无效。')
        folder=(root/author/pid).resolve()
        if folder.parent.parent!=root:raise PublicError('归档路径无效。')
        for file in sorted(folder.iterdir(),key=natural_key):
            if file.is_file() and (file.suffix.lower() in MEDIA or file.name in allowed_meta):
                relative=f'{author}/{pid}/{file.name}'
                if relative not in seen:entries.append((file,relative));seen.add(relative)
    if not entries:raise PublicError('没有可打包的归档文件。')
    first={k.lower():v for k,v in posts[0].items()}
    stamp=datetime.datetime.fromisoformat(first['date']).strftime('%y%m%d%H') if first.get('date') else '时间未知'
    suffix=(f'_等{len(posts)}个作品' if len(posts)>1 or not media_only else '')+('_纯媒体' if media_only else '')
    name=safe_name(f"{first['author']}@_{stamp}__{preview(first.get('text',''),10)}{suffix}",140)+'.zip'
    dest=root/'压缩包';dest.mkdir(exist_ok=True)
    path=dest/name;temp=dest/(name+'.tmp')
    password=str(req.get('password','')) if req.get('encrypt',False) else ''
    if req.get('encrypt',False) and not password:raise PublicError('已启用压缩包密码，但密码为空；请在模块设置填写密码。')
    try:
        cls=pyzipper.AESZipFile if password else zipfile.ZipFile
        with cls(temp,'w',compression=zipfile.ZIP_DEFLATED,compresslevel=1) as z:
            if password:z.setpassword(password.encode('utf-8'));z.setencryption(pyzipper.WZ_AES,nbits=256)
            for src,relative in entries:z.write(src,relative)
        os.replace(temp,path)
    finally:
        if temp.exists():temp.unlink()
    return {'ok':True,'text':'','posts':[{'archive':str(path)}]}

if __name__=='__main__':
    try:
        request=json.loads(sys.stdin.read())
        # Keep gallery-dl's normal output out of the structured protocol.
        import contextlib,io
        with contextlib.redirect_stdout(io.StringIO()),contextlib.redirect_stderr(io.StringIO()): result=execute(request)
    except PublicError as e:
        result={'ok':False,'text':str(e),'posts':[]}
        if e.code.startswith('cookie_'):
            from cookie_health import inspect_local
            state=inspect_local(request.get('cookies'))
            if e.code=='cookie_invalid':state.update(status='invalid',message=str(e))
            result['cookie']=state
            try:
                target=Path(request['archive_root'])/'cookie-status.json'
                temp=target.with_suffix('.tmp');temp.write_text(json.dumps(state,ensure_ascii=False),encoding='utf-8');os.replace(temp,target)
            except (OSError,KeyError):pass
    except Exception:result={'ok':False,'text':'本地归档处理失败，请检查目录权限、登录状态和插件配置。','posts':[]}
    sys.stdout.write(json.dumps(result,ensure_ascii=True,default=str))
