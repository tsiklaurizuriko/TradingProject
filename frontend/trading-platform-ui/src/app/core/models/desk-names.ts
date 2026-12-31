export const DeskNames = {
  strategy: 'Chart Strategy Bot',
  news: 'News Trading Bot',
  pump: 'Pump Short Bot',
  funding: 'Collect Funding Bot',
} as const;

export function deskDisplayName(source: string | null | undefined): string {
  const name = (source ?? '').trim();
  switch (name.toLowerCase()) {
    case 'news':
    case 'news trading bot':
      return DeskNames.news;
    case 'pump shorts':
    case 'pump short bot':
      return DeskNames.pump;
    case 'funding take':
    case 'collect funding bot':
      return DeskNames.funding;
    case 'strategy bots':
    case 'chart strategy bot':
      return DeskNames.strategy;
    default:
      return name;
  }
}
