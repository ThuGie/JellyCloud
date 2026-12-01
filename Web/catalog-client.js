(() => {
    if (window.__jellycloudCatalogBoot) return;
    window.__jellycloudCatalogBoot = true;
    let view;
    const client = () => {
        const api = window.ApiClient;
        return api?.getCurrentUserId?.() && api?.accessToken?.() ? api : null;
    };
    const owner = api => api.serverId() + ':' + api.getCurrentUserId();
    const node = (tag, text, cls) => { const n = document.createElement(tag); if (text !== undefined) n.textContent = text; if (cls) n.className = cls; return n; };
    function mount(api) {
        const host = node('div'); host.id = 'jellycloud-stock-catalog';
        Object.assign(host.style, { position: 'fixed', inset: '4rem 0 0', zIndex: '9', overflow: 'auto' });
        const shadow = host.attachShadow({ mode: 'open' });
        const style = node('style'); style.textContent = `
            :host{color:var(--jf-palette-text-primary,#eee);background:var(--jf-palette-background-default,#101010);font-family:inherit;color-scheme:dark}
            *{box-sizing:border-box}main{max-width:84rem;margin:auto;padding:1.5rem}h1{font-size:2rem;margin:0 0 1rem}h2{font-size:1rem;margin:.5rem 0;line-height:1.4}p{line-height:1.55;max-width:70ch}a{color:inherit}button,input,select{font:inherit;color:inherit;background:#242424;border:1px solid #676767;border-radius:.3rem;padding:.65rem .8rem}button{cursor:pointer}button:disabled{opacity:.5;cursor:default}:focus-visible{outline:2px solid #00a4dc;outline-offset:3px}label{display:grid;gap:.35rem}form,.actions{display:flex;gap:.75rem;flex-wrap:wrap;align-items:end}form{margin:1rem 0}input{min-width:12rem}select{max-width:100%}.status{min-height:1.6rem;color:#c5c5c5}.grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(145px,1fr));gap:1.5rem 1rem}.card{padding:0;border:0;background:transparent;text-align:left;width:100%;align-self:start}.art{width:100%;aspect-ratio:2/3;object-fit:cover;background:#292929;border-radius:.45rem;display:block}.meta{font-size:.875rem;line-height:1.5;color:#c5c5c5}.pager{justify-content:center;margin:2rem 0}.detail{display:flex;gap:1.5rem;margin-top:1.5rem}.detail>.art{width:10rem;flex-shrink:0;align-self:start}.primary{background:#00a4dc;color:#061722;border-color:transparent}.detail .actions{margin:1rem 0}::selection{background:#00a4dc;color:#061722}@media(max-width:600px){main{padding:1rem}h1{font-size:1.6rem}.detail{gap:1rem}.detail>.art{width:5rem}input{min-width:0;width:100%}form>label:first-child{width:100%}}
        `;
        const main = node('main'); shadow.append(style, main); document.body.append(host);
        const state = { host, api, key: owner(api), active: null, page: 0, query: '', media: '', provider: '', genre: '', sort: 'latest' };
        const alive = () => view === state && client() && owner(client()) === state.key;
        async function request(path, query = {}, post = false) {
            const url = new URL(api.getUrl(path), location.href);
            if (url.origin !== location.origin) throw Error('Unexpected server origin.');
            for (const [key, value] of Object.entries(query)) if (value !== '') url.searchParams.set(key, value);
            const headers = {}; api.setRequestHeaders(headers);
            const response = await fetch(url, { headers, signal: state.active.signal, cache: 'no-store', method: post ? 'POST' : 'GET' });
            if (!alive()) throw Error('Account changed.');
            if (!response.ok) throw Error(response.status === 401 || response.status === 403 ? 'Sign in to Jellyfin to browse this catalog.' : 'The catalog request failed. Please try again.');
            return response.json();
        }
        function begin() { state.active?.abort(); state.active = new AbortController(); }
        function button(text, action, cls) { const b = node('button', text, cls); b.type = 'button'; b.onclick = action; return b; }
        function image(poster) { if (!/^https:\/\//.test(poster || '')) return node('div', undefined, 'art'); const img = node('img', undefined, 'art'); img.src = poster; img.alt = ''; img.loading = 'lazy'; img.referrerPolicy = 'no-referrer'; return img; }
        function field(label, control) { const l = node('label', label); l.append(control); return l; }
        async function open(source, status, controls) {
            begin(); const opening = state.active; controls.querySelectorAll('button').forEach(b => b.disabled = true); status.textContent = 'Opening ' + source.provider + '…';
            try {
                const item = await request('JellyCloud/CatalogIndex/Open/' + encodeURIComponent(source.id), {}, true);
                if (!alive() || opening !== state.active || opening.signal.aborted) return;
                location.hash = (item.isFolder ? '#/list?parentId=' : '#/details?id=') + encodeURIComponent(item.id) + '&serverId=' + encodeURIComponent(api.serverId());
            } catch (error) { if (alive() && error.name !== 'AbortError') status.textContent = error.message; }
            finally { controls.querySelectorAll('button').forEach(b => b.disabled = false); }
        }
        async function detail(item) {
            begin(); const status = node('p', 'Loading available sources…', 'status'); status.setAttribute('role', 'status');
            const back = button('Back to catalog', load); main.replaceChildren(back, status);
            try {
                const title = await request('JellyCloud/CatalogIndex/Title/' + encodeURIComponent(item.id)); if (!alive()) return;
                const layout = node('section', undefined, 'detail'), info = node('div'), actions = node('div', undefined, 'actions');
                info.append(node('h1', title.name), node('p', [title.type, title.year, ...(title.genres || [])].filter(Boolean).join(' · '), 'meta'));
                if (title.overview) info.append(node('p', title.overview));
                info.append(actions); layout.append(image(title.poster), info); main.insertBefore(layout, status);
                for (const source of title.sources) actions.append(button(source.provider === source.package ? source.provider : source.provider + ' · ' + source.package, () => open(source, status, actions), 'primary'));
                status.textContent = title.sources.length > 1 ? 'Choose a source to open in Jellyfin.' : '';
                if (title.sources.length === 1) void open(title.sources[0], status, actions);
            } catch (error) { if (alive() && error.name !== 'AbortError') status.textContent = error.message; }
        }
        async function load() {
            begin(); main.replaceChildren(node('h1', 'Cloud catalog'));
            const home = node('a', 'Back to Jellyfin'); home.href = '#/home'; main.append(home);
            const form = node('form'), query = node('input'); query.type = 'search'; query.value = state.query; query.placeholder = 'Search movies and series'; query.maxLength = 100;
            const select = (options, value) => { const control = node('select'); control.append(...options.map(([label, key]) => new Option(label, key))); control.value = value; return control; };
            const media = select([['Movies and series',''],['Movies','Movie'],['Series','Series']], state.media);
            const provider = select([['All providers','']], ''), genre = select([['All genres','']], '');
            const sort = select([['Latest releases','latest'],['Recently added','added'],['Title A–Z','name']], state.sort);
            const search = node('button', 'Search'); search.type = 'submit';
            form.append(field('Search',query), field('Type',media), field('Genre',genre), field('Provider',provider), field('Sort',sort), search);
            const status = node('p', 'Loading catalog…', 'status'); status.setAttribute('role','status');
            const grid = node('div', undefined, 'grid'), pager = node('div', undefined, 'actions pager'); main.append(form,status,grid,pager);
            const refresh = () => { state.query = query.value.trim(); state.media = media.value; state.provider = provider.value; state.genre = genre.value; state.sort = sort.value; state.page = 0; void load(); };
            form.onsubmit = event => { event.preventDefault(); refresh(); }; for (const control of [media,provider,genre,sort]) control.onchange = refresh;
            try {
                const data = await request('JellyCloud/CatalogIndex', { query:state.query,media:state.media,provider:state.provider,genre:state.genre,sort:state.sort,skip:state.page*48,limit:48 });
                if (!alive()) return;
                provider.append(...data.providers.map(p => new Option(p.name,p.name))); provider.value = state.provider;
                genre.append(...(data.genres || []).map(g => new Option(g,g))); genre.value = state.genre;
                status.textContent = data.total + ' titles';
                for (const item of data.items) {
                    const card = button('', () => detail(item), 'card'); card.append(image(item.poster),node('h2',item.name),node('div',[item.type,item.year,item.sources.length+' source'+(item.sources.length===1?'':'s'),item.provider].filter(Boolean).join(' · '),'meta')); grid.append(card);
                }
                if (!data.items.length) grid.append(node('p','No titles match these filters. Try another search or provider.'));
                if (state.page) pager.append(button('Previous',()=>{state.page--;void load();host.scrollTop=0;}));
                if ((state.page+1)*48 < data.total) pager.append(button('Next',()=>{state.page++;void load();host.scrollTop=0;}));
            } catch (error) { if (alive() && error.name !== 'AbortError') status.textContent = error.message; }
        }
        state.load = load;
        return state;
    }
    function sync() {
        const [path, params] = location.hash.split('?');
        const wanted = path === '#/home' && new URLSearchParams(params).get('jellycloud') === 'catalog';
        const api = client();
        if (view && (!wanted || !api || owner(api) !== view.key)) { view.active?.abort(); view.host.remove(); view = null; }
        if (!wanted || !api) return;
        if (document.body.classList.contains('jn-enhanced')) { location.hash = '#/home?jellynet=cloud'; return; }
        if (!view) { view = mount(api); void view.load(); }
        const header = [...document.querySelectorAll('.skinHeader:not(.osdHeader),header.MuiAppBar-root')].find(n => n.getBoundingClientRect().height > 0 && n.getBoundingClientRect().width > 0);
        view.host.style.top = (header ? Math.max(0,header.getBoundingClientRect().bottom) : 64) + 'px';
    }
    addEventListener('hashchange',sync); addEventListener('popstate',sync); addEventListener('resize',sync);
    setInterval(()=>{if(!document.hidden)sync();},1000); sync();
})();
