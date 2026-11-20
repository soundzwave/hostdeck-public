
// Bind Linux navigation directly to each button. A touch on an SVG child must
// resolve to the button, independently of WebKit's delegated SVG event target.
for (const button of document.querySelectorAll('.nav[data-page]')) {
  button.addEventListener('click', event => {
    event.stopPropagation();
    post({ t: 'page', name: button.dataset.page });
  });
}
