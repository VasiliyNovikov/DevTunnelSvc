const launch = document.querySelector('#launch');
if (launch) {
    launch.requestSubmit();
} else {
    const protocol = document.querySelector('#Protocol');
    const web = document.querySelector('#web-fields');
    const ssh = document.querySelector('#ssh-fields');
    function selectProtocol() {
        const terminal = protocol.value === 'ssh';
        web.hidden = web.disabled = terminal;
        ssh.hidden = ssh.disabled = !terminal;
        document.querySelector('#connection button').disabled = terminal && !document.querySelector('#Key').value;
    }
    protocol.addEventListener('change', selectProtocol);
    selectProtocol();
}
