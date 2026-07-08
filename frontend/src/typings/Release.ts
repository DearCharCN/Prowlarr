import ModelBase from 'App/ModelBase';
import { IndexerCategory } from 'Indexer/Indexer';

export interface ReleaseAudioInfo {
  language?: string;
  specification?: string;
}

interface Release extends ModelBase {
  guid: string;
  categories: IndexerCategory[];
  protocol: string;
  title: string;
  sortTitle: string;
  fileName: string;
  infoUrl: string;
  downloadUrl?: string;
  magnetUrl?: string;
  indexerId: number;
  indexer: string;
  age: number;
  ageHours: number;
  ageMinutes: number;
  publishDate: string;
  size?: number;
  files?: number;
  grabs?: number;
  seeders?: number;
  leechers?: number;
  indexerFlags: string[];
  languages: string[];
  subs: string[];
  audioInfo: ReleaseAudioInfo[];
  mediaInfoStatus?: string;
  mediaInfoHandleId?: string;
  mediaInfoSearchId?: string;
  mediaInfoProgressStatus?: string;
  mediaInfoProgressCompleted?: number;
  mediaInfoProgressTotal?: number;
}

export default Release;
