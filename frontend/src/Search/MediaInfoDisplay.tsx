import React from 'react';
import Popover from 'Components/Tooltip/Popover';
import type TooltipPosition from 'Helpers/Props/TooltipPosition';
import { tooltipPositions } from 'Helpers/Props';
import { ReleaseAudioInfo } from 'typings/Release';
import translate from 'Utilities/String/translate';

function isNonEmptyString(value?: string): value is string {
  return !!value;
}

function formatList(values: string[] = []) {
  return values.filter(isNonEmptyString).join(', ');
}

export function getAudioDetailItems(
  languages: string[] = [],
  audioInfo: ReleaseAudioInfo[] = []
) {
  if (audioInfo.length) {
    return audioInfo
      .map(({ language, specification }) => {
        if (language && specification) {
          return `${language}: ${specification}`;
        }

        return language || specification;
      })
      .filter(isNonEmptyString);
  }

  return languages.filter(isNonEmptyString);
}

export function getSubtitleDetailItems(subs: string[] = []) {
  return subs.filter(isNonEmptyString);
}

export function formatAudioInfo(
  languages: string[] = [],
  audioInfo: ReleaseAudioInfo[] = []
) {
  return getAudioDetailItems(languages, audioInfo).join('; ');
}

export function formatSubtitles(subs: string[] = []) {
  return formatList(subs);
}

export function getAudioDisplayText(
  languages: string[] = [],
  audioInfo: ReleaseAudioInfo[] = []
) {
  const details = getAudioDetailItems(languages, audioInfo);

  if (details.length > 1) {
    return translate('MultiAudioTracks');
  }

  return details[0] || '-';
}

export function getSubtitleDisplayText(subs: string[] = []) {
  const details = getSubtitleDetailItems(subs);

  if (details.length > 1) {
    return translate('MultiSubtitles');
  }

  return details[0] || '-';
}

interface MediaInfoDisplayProps {
  className?: string;
  details: string[];
  title: string;
  value: string;
  position?: TooltipPosition;
}

function MediaInfoDisplay({
  className,
  details,
  title,
  value,
  position = tooltipPositions.LEFT,
}: MediaInfoDisplayProps) {
  if (!details.length) {
    return <span className={className}>-</span>;
  }

  if (details.length === 1) {
    return (
      <span className={className} title={details[0]}>
        {value}
      </span>
    );
  }

  return (
    <Popover
      anchor={<span className={className}>{value}</span>}
      title={title}
      body={
        <ul>
          {details.map((detail, index) => {
            return <li key={index}>{detail}</li>;
          })}
        </ul>
      }
      position={position}
      canFlip={true}
    />
  );
}

export default MediaInfoDisplay;
