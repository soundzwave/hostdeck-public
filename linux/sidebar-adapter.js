
// Bind sidebar navigation directly and avoid also dispatching its delegated action.
for (const button of document.querySelectorAll('.nav[data-page]')) {
  button.addEventListener('click', event => {
    event.stopPropagation();
    post({ t: 'page', name: button.dataset.page });
  });
}
