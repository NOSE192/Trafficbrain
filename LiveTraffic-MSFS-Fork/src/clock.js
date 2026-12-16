// Monotonic wall-clock seconds. Unlike Date.now() it does not jump when Windows
// corrects the system time (seen in the logs: all aircraft moved at once when the
// clock was adjusted), so display time and data timestamps stay consistent.
const origin = Date.now() - performance.now();

export function nowSec() {
    return (origin + performance.now()) / 1000;
}
