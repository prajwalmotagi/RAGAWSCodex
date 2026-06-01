import { CommonModule } from '@angular/common';
import { Component, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import {
  Api,
  CodeAskResponse,
  CodeIndexedFile,
  CodeSnippet,
  CodeUploadResponse
} from '../../api';
import { Auth } from '../../auth';

@Component({
  selector: 'app-code-navigator',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink],
  templateUrl: './code-navigator.html',
  styleUrl: './code-navigator.css'
})
export class CodeNavigatorPage {

  private readonly api = inject(Api);

  readonly auth = inject(Auth);

  readonly selectedFiles = signal<File[]>([]);

  readonly projectId = signal<string>('default');

  readonly question = signal<string>('');

  readonly uploadResponse = signal<CodeUploadResponse | null>(null);

  readonly indexedFiles = signal<CodeIndexedFile[]>([]);

  readonly askResponse = signal<CodeAskResponse | null>(null);

  readonly errorMessage = signal<string>('');

  readonly loadingUpload = signal<boolean>(false);

  readonly loadingFiles = signal<boolean>(false);

  readonly loadingAsk = signal<boolean>(false);

  readonly selectedFileSummary = computed(() => {
    const files = this.selectedFiles();

    if (files.length === 0)
      return 'No files selected';

    if (files.length === 1)
      return files[0].name;

    return `${files.length} files selected`;
  });

  readonly selectedFileNames = computed(() =>
    this.selectedFiles().map(file => file.name));

  onFilesSelected(event: Event): void {
    const input = event.target as HTMLInputElement;
    const files = Array.from(input.files ?? []);

    this.selectedFiles.set(files);
    this.errorMessage.set('');
  }

  clearFiles(fileInput: HTMLInputElement): void {
    fileInput.value = '';
    this.selectedFiles.set([]);
  }

  uploadCode(): void {
    const files = this.selectedFiles();

    if (files.length === 0 || this.loadingUpload())
      return;

    this.loadingUpload.set(true);
    this.errorMessage.set('');

    this.api.uploadCodeFiles(
      files,
      this.projectId().trim() || 'default'
    ).subscribe({
      next: response => {
        this.uploadResponse.set(response);
        this.indexedFiles.set(response.files);
        this.loadingUpload.set(false);
      },
      error: error => {
        this.errorMessage.set(
          error?.error?.detail ||
          error?.error ||
          'Code files could not be indexed.'
        );
        this.loadingUpload.set(false);
      }
    });
  }

  refreshIndexedFiles(): void {
    if (this.loadingFiles())
      return;

    this.loadingFiles.set(true);
    this.errorMessage.set('');

    this.api.getCodeProjectFiles(
      this.projectId().trim() || 'default'
    ).subscribe({
      next: files => {
        this.indexedFiles.set(files);
        this.loadingFiles.set(false);
      },
      error: error => {
        this.errorMessage.set(
          error?.error?.detail ||
          error?.error ||
          'Indexed code files could not be loaded.'
        );
        this.loadingFiles.set(false);
      }
    });
  }

  askCode(): void {
    const question = this.question().trim();

    if (!question || this.loadingAsk())
      return;

    this.loadingAsk.set(true);
    this.errorMessage.set('');

    this.api.askCodeQuestion({
      question,
      projectId: this.projectId().trim() || 'default',
      topK: 8
    }).subscribe({
      next: response => {
        this.askResponse.set(response);
        this.loadingAsk.set(false);
      },
      error: error => {
        this.errorMessage.set(
          error?.error?.detail ||
          error?.error ||
          'Code search failed.'
        );
        this.loadingAsk.set(false);
      }
    });
  }

  lineRange(snippet: CodeSnippet): string {
    return snippet.startLine === snippet.endLine
      ? `Line ${snippet.startLine}`
      : `Lines ${snippet.startLine}-${snippet.endLine}`;
  }
}
