"""Durable, read-only X notification ingestion and QQ delivery outbox."""
import json, re, time

class NotificationReadError(Exception):
    def __init__(self,status,message):self.status=status;super().__init__(message)

def schema(db):
    db.executescript('''
    CREATE TABLE IF NOT EXISTS x_notify_state(key TEXT PRIMARY KEY,value TEXT);
    CREATE TABLE IF NOT EXISTS x_notify_sources(author TEXT PRIMARY KEY,watermark TEXT,checked REAL DEFAULT 0);
    CREATE TABLE IF NOT EXISTS x_notify_seen(id TEXT PRIMARY KEY,author TEXT,seen REAL);
    CREATE TABLE IF NOT EXISTS x_notify_outbox(id INTEGER PRIMARY KEY,post_id TEXT,target TEXT,
      author TEXT,state TEXT,attempts INTEGER DEFAULT 0,next_try REAL DEFAULT 0,updated REAL,note TEXT,
      UNIQUE(post_id,target));
    ''')
    # A crash after sending starts cannot prove whether QQ received the message.
    with db:
        db.execute("UPDATE x_notify_outbox SET state='uncertain',note='发送时进程退出，请人工核对',updated=? WHERE state='sending' AND updated<?",(time.time(),time.time()-1200))
        db.execute("UPDATE x_notify_outbox SET state='pending',note='归档中断，待继续' WHERE state='preparing' AND updated<?",(time.time()-1200,))

def get(db,key,default=''):
    row=db.execute('SELECT value FROM x_notify_state WHERE key=?',(key,)).fetchone()
    return row[0] if row else default

def put(db,key,value):
    db.execute('INSERT OR REPLACE INTO x_notify_state VALUES(?,?)',(key,str(value)))

def snowtime(pid):
    return ((int(pid)>>22)+1288834974657)/1000

def ingest(db,items,target,cutoff):
    for pid,author,media in items:
        fresh=db.execute('INSERT OR IGNORE INTO x_notify_seen VALUES(?,?,?)',(pid,author,time.time())).rowcount
        start_id=str(max(0,(int(cutoff*1000)-1288834974657)<<22))
        db.execute("INSERT OR IGNORE INTO x_notify_sources VALUES(?,?,0)",(author,start_id))
        if fresh and media and snowtime(pid)>=cutoff:
            db.execute("INSERT OR IGNORE INTO x_notify_outbox(post_id,target,author,state,updated,note) VALUES(?,?,?,'pending',?,'')",(pid,target,author,time.time()))

def page(api,cursor=''):
    params=dict(api.params,count=50)
    if cursor:params['cursor']=cursor
    url=api.root+'/2/notifications/device_follow.json'
    api._transaction_id(url)
    response=api.extractor.session.get(url,params=params,headers=api.headers,timeout=20,allow_redirects=False)
    try:data=response.json()
    except ValueError:data={}
    from cookie_health import classify_response
    state,message=classify_response(response.status_code,data)
    if response.status_code!=200 or data.get('errors'):
        raise NotificationReadError(state,message)
    if 'timeline' not in data or 'globalObjects' not in data:raise RuntimeError('notification schema')
    entries=[]
    for instruction in data['timeline'].get('instructions',[]):
        entries.extend(instruction.get('addEntries',{}).get('entries',[]))
        if 'replaceEntry' in instruction:entries.append(instruction['replaceEntry']['entry'])
    ids=[];bottom=''
    for entry in entries:
        eid=entry.get('entryId','');content=entry.get('content',{})
        if eid.startswith(('tweet-','sq-I-t-')):
            pid=content.get('item',{}).get('content',{}).get('tweet',{}).get('id')
            if pid:ids.append(str(pid))
        if eid.startswith(('cursor-bottom-','sq-cursor-bottom')):
            bottom=content.get('operation',{}).get('cursor',{}).get('value','')
    objects=data['globalObjects'];items=[]
    for pid in ids:
        tweet=objects.get('tweets',{}).get(pid,{})
        user=objects.get('users',{}).get(tweet.get('user_id_str'),{})
        author=user.get('screen_name','').lower()
        if not re.fullmatch(r'[a-z0-9_]{1,15}',author) or 'retweeted_status_id_str' in tweet:continue
        media=bool(tweet.get('extended_entities',{}).get('media') or tweet.get('entities',{}).get('media'))
        items.append((pid,author,media))
    return items,bottom

def status(db):
    counts={r[0]:r[1] for r in db.execute('SELECT state,COUNT(*) FROM x_notify_outbox GROUP BY state')}
    return '通知订阅：'+('已建立断点' if get(db,'initialized') else '尚未建立断点')+'；待发 %d，已发 %d，失败 %d，待核对 %d。%s'%(
        counts.get('pending',0)+counts.get('preparing',0),counts.get('sent',0),counts.get('failed',0),counts.get('uncertain',0),get(db,'message'))

def execute(db,req,backend):
    schema(db);action=req['action'];now=time.time();target=str(req.get('notification_group',''))
    if action=='notification_status':return {'ok':True,'text':status(db)}
    if not target.isdigit() or int(target)<=0:raise backend.PublicError('请先设置通知推送群号。')
    if action=='notification_recover':
        with db:
            db.execute("UPDATE x_notify_outbox SET state='pending',note='重启后继续归档' WHERE state='preparing' AND target=?",(target,))
            db.execute("UPDATE x_notify_outbox SET state='uncertain',note='发送时进程退出，请人工核对' WHERE state='sending' AND target=?",(target,))
        return {'ok':True,'text':status(db)}
    if action=='notification_mark':
        state=req.get('author');pid=req.get('url')
        if state not in ('sending','sent','failed','uncertain','retry','defer'):raise backend.PublicError('队列状态无效。')
        with db:
            row=db.execute('SELECT * FROM x_notify_outbox WHERE id=? AND target=?',(pid,target)).fetchone()
            if row:
                if state=='defer':
                    db.execute("UPDATE x_notify_outbox SET state='pending',updated=?,note='等待允许推送时段' WHERE id=?",(now,pid))
                elif state=='retry':
                    attempts=row['attempts']+1
                    db.execute("UPDATE x_notify_outbox SET state=?,attempts=?,next_try=?,updated=?,note=? WHERE id=?",('pending' if attempts<3 else 'failed',attempts,now+600*attempts,now,'归档失败；有限重试',pid))
                else:db.execute('UPDATE x_notify_outbox SET state=?,updated=?,note=? WHERE id=?',(state,now,'QQ发送结果待人工核对' if state=='uncertain' else '',pid))
        return {'ok':True,'text':status(db)}
    if action=='notification_next':
        with db:
            row=db.execute("SELECT * FROM x_notify_outbox WHERE target=? AND state='pending' AND next_try<=? ORDER BY LENGTH(post_id),post_id LIMIT 1",(target,now)).fetchone()
            if row:db.execute("UPDATE x_notify_outbox SET state='preparing',updated=? WHERE id=?",(now,row['id']))
        return {'ok':True,'deliveryId':str(row['id']) if row else '', 'deliveryUrl':'https://x.com/i/status/'+row['post_id'] if row else ''}
    if action!='notification_poll':raise backend.PublicError('通知命令无效。')
    from cookie_health import inspect_local
    health=inspect_local(req.get('cookies'))
    if health['status'] in ('expired','invalid','missing','missing_auth','invalid_format'):
        raise backend.PublicError(health['message'],'cookie_'+health['status'])
    initialized=bool(get(db,'initialized'))
    cutoff=float(get(db,'cutoff',str(now)))
    ext=backend.extractor.find('https://x.com/notifications');ext.initialize()
    def fetch(cursor=''):
        try:return page(ext.api,cursor)
        except NotificationReadError as error:
            with db:put(db,'message',str(error))
            raise backend.PublicError(str(error),'cookie_invalid' if error.status=='invalid' else '')
    # Read head every time; separately resume deep backlog so new notices cannot
    # disappear while the offline backlog is draining. Each page commits atomically.
    head,bottom=fetch()
    with db:
        all_new=bool(head) and all(not db.execute('SELECT 1 FROM x_notify_seen WHERE id=?',(x[0],)).fetchone() for x in head)
        ingest(db,head,target,cutoff)
        if not initialized:
            put(db,'cutoff',now);put(db,'initialized',1)
        resume=get(db,'cursor') or (bottom if initialized and all_new else '')
        put(db,'cursor',resume)
    for _ in range(max(0,min(9,int(req.get('notification_pages',1)))-1)):
        if not resume:break
        items,nxt=fetch(resume)
        with db:
            ingest(db,items,target,cutoff)
            resume=nxt if nxt!=resume else ''
            put(db,'cursor',resume)
    # Explicit fallback authors start with a baseline, never a historic flood.
    for author in re.split(r'[,，;；\s]+',req.get('notification_authors','').lower()):
        author=author.lstrip('@')
        if re.fullmatch(r'[a-z0-9_]{1,15}',author):
            start_id=str(max(0,(int(cutoff*1000)-1288834974657)<<22))
            with db:db.execute("INSERT OR IGNORE INTO x_notify_sources VALUES(?,?,0)",(author,start_id))
    sources=db.execute('SELECT * FROM x_notify_sources ORDER BY checked,author').fetchall()
    gap=False
    for source in sources:
        posts,_,_=backend.collect('https://x.com/'+source['author']+'/media',int(req['index_limit']),source['author'])
        ids=sorted(posts,key=int)
        watermark=source['watermark'];new=[pid for pid in ids if not watermark or int(pid)>int(watermark)]
        # If the source was known, bridge every returned media post after its
        # watermark. A capped scan never claims the gap is completely covered.
        source_gap=bool(watermark and ids and int(ids[0])>int(watermark) and len(ids)>=int(req['index_limit']))
        gap=gap or source_gap
        with db:
            if watermark:ingest(db,[(pid,source['author'],True) for pid in new],target,cutoff)
            if ids and not source_gap:db.execute('UPDATE x_notify_sources SET watermark=? WHERE author=?',(str(max(int(watermark or '0'),int(ids[-1]))),source['author']))
            db.execute('UPDATE x_notify_sources SET checked=? WHERE author=?',(now,source['author']))
    with db:
        put(db,'last_poll',now)
        put(db,'message','作者补漏达到索引上限，覆盖不完整；请提高索引上限。' if gap else '上次检查成功；仅转发有媒体的新作品。')
    return {'ok':True,'text':status(db)}
