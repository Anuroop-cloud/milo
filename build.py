import pathlib
root = pathlib.Path(__file__).parent
js = (root/'mascot.js').read_text()
html = (root/'src/showcase.html').read_text().replace('/*__MASCOT_JS__*/', js)
(root/'dist').mkdir(exist_ok=True)
(root/'dist/index.html').write_text(html)
print('built', len(html), 'bytes')
