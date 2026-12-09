function scribefinCanSync(item, user) {
    return user?.Policy?.IsAdministrator === true
        && item.Type === 'Book'
        && !item.IsFolder
        && typeof item.Path === 'string'
        && /\.epub$/i.test(item.Path)
        && !/^[a-z][a-z\d+.-]*:\/\//i.test(item.Path);
}

function scribefinSync(client, itemId, toast, done) {
    toast('Synchronizing metadata to file…');
    Promise.resolve()
        .then(() => client.ajax({
            type: 'POST',
            url: client.getUrl('ScribeFin/Items/' + encodeURIComponent(itemId) + '/Sync'),
            dataType: 'json'
        }))
        .then(result => toast(result.message))
        .catch(async error => {
            let message;
            try {
                message = (await error.json()).message;
            } catch {
                // Jellyfin may respond with an empty authorization or network error.
            }
            toast(message || 'Could not sync metadata. Check the Jellyfin server log.');
        })
        .finally(done);
}
