import { DestroyRef } from '@angular/core';
import { Observable } from 'rxjs';

/** Loads now, on every period, and whenever `changed` fires. Everything stops with the owner. */
export function startDeskPoll(destroyRef: DestroyRef, load: () => void, changed?: Observable<void>, periodMs = 15000): void {
  void load();
  const timer = setInterval(() => void load(), periodMs);
  const subscription = changed?.subscribe(() => void load());
  destroyRef.onDestroy(() => {
    clearInterval(timer);
    subscription?.unsubscribe();
  });
}
