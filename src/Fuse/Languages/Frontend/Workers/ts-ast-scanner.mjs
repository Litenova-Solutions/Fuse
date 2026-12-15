export function scanSource(_filePath, _content) {
  return { imports: [], exports: [], declaresContract: false, lineCount: 0, isGeneratedClient: false, clientGeneratorHint: null };
}

export function mergeThreeWay(_filePath, _baseText, _leftText, _rightText) {
  return { merged: false, mergedContent: null, conflictReason: 'not implemented' };
}
