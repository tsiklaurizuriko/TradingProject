import { Component, computed, inject } from '@angular/core';
import { ListQuery } from '../../shared/lists/list-query';
import { SortBtnComponent } from '../../shared/lists/list-tools';
import { ToastService } from '../../core/ui/toast.service';

@Component({
  selector: 'app-notifications-page',
  imports: [SortBtnComponent],
  styles: [`
    .watch-row { grid-template-columns: 0.9fr 1.4fr; cursor: default; }
  `],
  template: `
    <section class="panel">
      @if (toast.history().length === 0) {
        <p class="empty-state">No notifications in this session.</p>
      } @else {
        <div class="watch-row watch-head">
          <app-sort-btn column="title" [query]="list">Title</app-sort-btn>
          <app-sort-btn column="message" [query]="list">Message</app-sort-btn>
        </div>
        @for (item of rows(); track item.id) {
          <div class="watch-row">
            <span>{{ item.title }}</span>
            <span class="tiny">{{ item.message }}</span>
          </div>
        }
      }
    </section>
  `,
})
export class NotificationsPage {
  readonly toast = inject(ToastService);
  readonly list = new ListQuery();
  readonly rows = computed(() =>
    this.list.apply(
      this.toast.history(),
      (item) => [item.title, item.message],
      {
        time: (item) => item.id,
        title: (item) => item.title,
        message: (item) => item.message,
      },
    ),
  );
}
